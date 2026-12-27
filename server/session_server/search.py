"""Поиск SearXNG и извлечение текста страниц для этапа 2."""

from __future__ import annotations

import asyncio
import json
import re
from dataclasses import dataclass, field
from html import unescape

import httpx
import trafilatura
from pydantic import ValidationError

from .protocol import SourceItem
from .settings import Settings

_TAG_RE = re.compile(r"<[^>]+>")
_SCRIPT_RE = re.compile(r"<(script|style)[^>]*>.*?</\1>", re.S | re.I)
_SPACE_RE = re.compile(r"\s+")


class SearchUnavailable(Exception):
    """Сбой поиска; подробности сети не показываются клиенту."""


@dataclass(slots=True)
class SearchOutcome:
    """До пяти источников и текст не более чем трёх успешных страниц."""

    items: list[SourceItem] = field(default_factory=list)
    pages: dict[str, str] = field(default_factory=dict)


def extract_text(html: str, limit: int = 4000) -> str:
    """Извлечение основного текста; пустой HTML эвристикой не подменяется."""
    text = trafilatura.extract(html, include_comments=False, include_tables=False)
    if text:
        return text[:limit]
    cleaned = _SCRIPT_RE.sub(" ", html)
    cleaned = _TAG_RE.sub(" ", unescape(cleaned))
    return _SPACE_RE.sub(" ", cleaned).strip()[:limit]


class SearchClient:
    """Сетевые вызовы изолированы здесь и в тестах заменяются фейком."""

    def __init__(
        self,
        settings: Settings,
        *,
        search_http: httpx.AsyncClient | None = None,
        page_http: httpx.AsyncClient | None = None,
    ) -> None:
        self.base_url = settings.searxng_url.rstrip("/")
        self.timeout_s = settings.search_timeout_s
        self.page_budget_s = settings.search_page_budget_s
        self._owns_search_http = search_http is None
        self._owns_page_http = page_http is None
        self._search_http = search_http or httpx.AsyncClient(
            timeout=httpx.Timeout(self.timeout_s)
        )
        self._page_http = page_http or httpx.AsyncClient(
            timeout=httpx.Timeout(self.page_budget_s + 1.0),
            headers={"User-Agent": "session-server/1.0"},
        )

    async def _fetch_page(self, url: str) -> str:
        try:
            response = await self._page_http.get(url, follow_redirects=True)
            response.raise_for_status()
        except (httpx.HTTPError, asyncio.TimeoutError):
            return ""
        # trafilatura синхронная и не должна блокировать event loop.
        return await asyncio.to_thread(extract_text, response.text)

    async def _fetch_pages(self, urls: list[str]) -> dict[str, str]:
        tasks = [asyncio.create_task(self._fetch_page(url)) for url in urls]
        try:
            async with asyncio.timeout(self.page_budget_s):
                values = await asyncio.gather(*tasks)
        except TimeoutError:
            for task in tasks:
                task.cancel()
            values = await asyncio.gather(*tasks, return_exceptions=True)
        pages: dict[str, str] = {}
        for url, value in zip(urls, values):
            if isinstance(value, str) and value.strip():
                pages[url] = value
        return pages

    async def search(self, query: str) -> SearchOutcome:
        """SearXNG JSON, пять результатов и общий бюджет загрузки страниц."""
        try:
            response = await self._search_http.get(
                f"{self.base_url}/search",
                params={"q": query, "format": "json", "language": "ru"},
            )
            response.raise_for_status()
            data = response.json()
        except (httpx.HTTPError, asyncio.TimeoutError, json.JSONDecodeError, TypeError, ValueError) as exc:
            raise SearchUnavailable from exc
        raw_results = data.get("results", []) if isinstance(data, dict) else []
        if not isinstance(raw_results, list):
            raise SearchUnavailable

        items: list[SourceItem] = []
        for raw in raw_results:
            if len(items) == 5:
                break
            if not isinstance(raw, dict):
                continue
            try:
                url = raw.get("url")
                title = raw.get("title")
                snippet = raw.get("content") or ""
                if not isinstance(url, str) or not isinstance(title, str):
                    continue
                if not isinstance(snippet, str):
                    snippet = ""
                item = SourceItem(
                    title=title.strip() or url,
                    url=url,
                    snippet=snippet.strip(),
                )
            except (ValidationError, ValueError):
                continue
            items.append(item)
        if not items:
            return SearchOutcome()
        pages = await self._fetch_pages([item.url for item in items[:3]])
        return SearchOutcome(items=items, pages=pages)

    async def close(self) -> None:
        if self._owns_search_http:
            await self._search_http.aclose()
        if self._owns_page_http:
            await self._page_http.aclose()
