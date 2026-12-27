#!/usr/bin/env python3
"""Замер задержек поиска SearXNG и загрузки страниц (задача 02).

Закрывает пункты плана:
- PLAN.md «Этап 0. SearXNG»: время поиска и загрузки страниц;
- PLAN.md «Этап 2. Поиск»: до пяти результатов, текст максимум трёх страниц,
  общий тайм-аут 2,5 с; замеряем долю страниц, уложившихся в тайм-аут.

Что измеряется на 30 правдоподобных запросах:
- время ответа /search?format=json (p50/p95);
- для первых 3 результатов — загрузка страницы и извлечение текста
  (trafilatura, если установлен; иначе — эвристика по HTML) с общим
  тайм-аутом 2,5 с на запрос; доля страниц, уложившихся в тайм-аут.

Скрипт работает с локальным SearXNG (по умолчанию 127.0.0.1:8888; из dev-
контейнера адрес задаётся через SEARXNG_URL, см. deploy/compose.yml).
Секретов нет.

Пример:
  uv run --group bench python ../bench/search_latency.py \\
      --out ../reports/stage0/search_latency.json
"""

from __future__ import annotations

import argparse
import asyncio
import json
import os
import re
import sys
import time
from contextlib import suppress
from dataclasses import dataclass, field
from html import unescape
from pathlib import Path

import httpx

sys.path.insert(0, str(Path(__file__).resolve().parent))
from asr_common import stats  # общие p50/p95 из задачи 01

try:
    import trafilatura  # type: ignore
except ImportError:  # извлечение текста эвристикой, зависимость необязательна
    trafilatura = None

# По умолчанию SearXNG на loopback хоста. Внутри dev-контейнера задайте
# SEARXNG_URL=http://searxng:8080 и поднимите dev-SearXNG:
# docker compose -f compose.dev.yml --profile search up -d searxng
DEFAULT_SEARX = os.environ.get("SEARXNG_URL", "http://127.0.0.1:8888")
FETCH_BUDGET_S = 2.5   # общий тайм-аут загрузки страниц на запрос (PLAN.md «Этап 2»)
PAGES_PER_QUERY = 3    # текст максимум трёх страниц (PLAN.md «Этап 2»)

# 30 правдоподобных запросов, какие могут возникнуть в рабочем звонке.
QUERIES = [
    "PostgreSQL connection pool настройка оптимальный размер",
    "как настроить автоматический бэкап PostgreSQL cron",
    "Kubernetes vs виртуальные машины для небольшой команды",
    "лимит запросов API best practices rate limiting",
    "как быстро добавить двухфакторную аутентификацию в веб-приложение",
    "Docker Compose healthcheck пример настройки",
    "GigaAM модель распознавания речи русский язык",
    "SearXNG search API JSON формат документация",
    "WASAPI захват звука процесса loopback Windows",
    "Silero VAD параметры порог паузы",
    "FastAPI WebSocket авторизация токен пример",
    "Caddy reverse proxy автоматический HTTPS настройка",
    "WPF приложение поверх всех окон always on top",
    "Kimi модель API OpenAI совместимый шлюз",
    "интеграционные тесты pytest async примеры",
    "оптимизация медленных запросов PostgreSQL индексы",
    "очередь сообщений RabbitMQ vs Redis streams",
    "мониторинг диска прогноз заполнения алерт",
    "выгрузка большого отчёта в фоне очередь задач",
    "DPAPI хранение токена Windows приложение",
    "горячие клавиши глобальные WPF RegisterHotKey",
    "ffmpeg конвертация аудио 16 кГц mono wav",
    "piper TTS русский голос синтез речи командная строка",
    "WER CER метрики качества распознавания речи",
    "trafilatura извлечение текста из HTML Python",
    "uv менеджер пакетов Python lock файл",
    "nginx limit_req zone настройка ограничения запросов",
    "grafana alert линейный прогноз заполнения диска",
    "OAuth 2.0 PKCE flow для десктопного приложения",
    "согласие на запись звонка персональные данные закон",
]

_TAG_RE = re.compile(r"<[^>]+>")
_SCRIPT_RE = re.compile(r"<(script|style)[^>]*>.*?</\1>", re.S | re.I)
_SPACE_RE = re.compile(r"\s+")


def extract_text(html: str, limit: int = 4000) -> str:
    """Извлечение текста страницы: trafilatura, иначе грубая эвристика."""
    if trafilatura is not None:
        text = trafilatura.extract(html, include_comments=False, include_tables=False)
        if text:
            return text[:limit]
    cleaned = _SCRIPT_RE.sub(" ", html)
    cleaned = _TAG_RE.sub(" ", unescape(cleaned))
    return _SPACE_RE.sub(" ", cleaned).strip()[:limit]


@dataclass
class PageResult:
    url: str
    ok: bool = False
    elapsed: float = 0.0
    chars: int = 0
    timed_out: bool = False
    error: str = ""


@dataclass
class QueryResult:
    index: int
    query: str
    search_elapsed: float = 0.0
    search_ok: bool = False
    results_count: int = 0
    pages: list[PageResult] = field(default_factory=list)
    fetch_elapsed: float = 0.0   # фактическое время загрузки до 3 страниц
    pages_in_budget: int = 0     # успешно загружены и извлечены до общего deadline
    fetch_timed_out: bool = False
    error: str = ""


async def _fetch_page(client: httpx.AsyncClient, url: str) -> PageResult:
    """Загрузка и извлечение текста одной страницы.

    Общий дедлайн контролируется снаружи через asyncio.timeout; HTTP-статус
    обязан быть успешным. Синхронное извлечение выносится из event loop.
    """
    page = PageResult(url=url)
    started = time.perf_counter()
    try:
        resp = await client.get(url, follow_redirects=True)
        resp.raise_for_status()
        text = await asyncio.to_thread(extract_text, resp.text)
        page.ok = True
        page.chars = len(text)
    except (httpx.HTTPError, asyncio.TimeoutError) as exc:
        page.error = type(exc).__name__[:80]
        if isinstance(exc, (httpx.TimeoutException, asyncio.TimeoutError)):
            page.timed_out = True
    page.elapsed = time.perf_counter() - started
    return page


async def fetch_pages(
    client: httpx.AsyncClient,
    urls: list[str],
    budget: float,
) -> tuple[list[PageResult], float, bool]:
    """Параллельная загрузка страниц с ОБЩИМ бюджетом времени.

    Возвращает (страницы, фактическое время, истёк ли бюджет). При отмене
    частичные результаты сохраняются, но не считаются успешно загруженными.
    """
    started = time.perf_counter()
    tasks = [asyncio.create_task(_fetch_page(client, url)) for url in urls]
    pages: list[PageResult | BaseException] = []
    timed_out = False
    try:
        async with asyncio.timeout(budget):
            pages = list(await asyncio.gather(*tasks, return_exceptions=True))
    except TimeoutError:
        timed_out = True
        # asyncio.timeout отменяет текущую задачу, но не обязан отменять
        # созданные нами задачи. Отменяем их и дожидаемся завершения явно.
        for task in tasks:
            task.cancel()
        with suppress(BaseException):
            await asyncio.gather(*tasks, return_exceptions=True)
        pages = [
            asyncio.CancelledError() if task.cancelled()
            else (task.exception() or task.result())
            for task in tasks
        ]

    result: list[PageResult] = []
    for url, item in zip(urls, pages):
        if isinstance(item, PageResult):
            result.append(item)
        else:
            result.append(PageResult(
                url=url,
                timed_out=True,
                error="budget exhausted" if timed_out else type(item).__name__[:80],
                elapsed=time.perf_counter() - started,
            ))
    return result, time.perf_counter() - started, timed_out


async def one_query(
    searx: httpx.AsyncClient,
    fetch_client: httpx.AsyncClient,
    base: str,
    index: int,
    query: str,
    pages: int,
    budget: float,
) -> QueryResult:
    """Поиск в SearXNG + загрузка первых страниц в пределах общего бюджета."""
    res = QueryResult(index=index, query=query)
    started = time.perf_counter()
    try:
        resp = await searx.get(
            f"{base}/search",
            params={"q": query, "format": "json", "language": "ru"},
        )
        resp.raise_for_status()
        data = resp.json()
        res.search_ok = True
    except (httpx.HTTPError, json.JSONDecodeError) as exc:
        res.error = f"{type(exc).__name__}: {exc}"[:160]
        res.search_elapsed = time.perf_counter() - started
        return res
    res.search_elapsed = time.perf_counter() - started

    results = [r for r in data.get("results", []) if isinstance(r, dict)][:pages]
    res.results_count = len(data.get("results", []))
    urls = [r.get("url", "") for r in results if r.get("url")]

    res.pages, res.fetch_elapsed, res.fetch_timed_out = await fetch_pages(
        fetch_client, urls, budget
    )
    res.pages_in_budget = sum(
        1 for page in res.pages
        if page.ok and not page.timed_out and page.elapsed <= budget
    )
    return res


def summarize(results: list[QueryResult]) -> dict:
    ok = [r for r in results if r.search_ok]
    searches = [r.search_elapsed for r in ok]
    fetches = [r.fetch_elapsed for r in ok if r.pages]
    total_pages = sum(len(r.pages) for r in ok)
    pages_ok = sum(1 for r in ok for p in r.pages if p.ok)
    in_budget = sum(r.pages_in_budget for r in ok)
    out: dict = {
        "queries": len(results),
        "search_ok": len(ok),
        "search_errors": len(results) - len(ok),
        "search_s": stats(searches),
        "fetch_s": stats(fetches),
        "pages_total": total_pages,
        "pages_loaded": pages_ok,
        "pages_in_budget": in_budget,
        "queries_fetch_timed_out": sum(1 for r in ok if r.fetch_timed_out),
    }
    if total_pages:
        out["pages_in_budget_ratio"] = in_budget / total_pages
        out["pages_loaded_ratio"] = pages_ok / total_pages
    return out


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    p = argparse.ArgumentParser(
        description=__doc__,
        formatter_class=argparse.RawDescriptionHelpFormatter,
    )
    p.add_argument("--base", default=DEFAULT_SEARX,
                   help=f"адрес SearXNG (по умолчанию {DEFAULT_SEARX})")
    p.add_argument("--count", type=int, default=30, help="число поисковых запросов (по умолчанию 30)")
    p.add_argument("--pages", type=int, default=PAGES_PER_QUERY,
                   help=f"страниц на запрос (по умолчанию {PAGES_PER_QUERY})")
    p.add_argument("--budget", type=float, default=FETCH_BUDGET_S,
                   help=f"общий тайм-аут загрузки страниц на запрос, с (по умолчанию {FETCH_BUDGET_S})")
    p.add_argument("--search-timeout", type=float, default=30.0, help="тайм-аут поискового запроса, с")
    p.add_argument("--concurrency", type=int, default=1, help="параллельных запросов (по умолчанию 1)")
    p.add_argument("--out", help="куда записать сырой JSON результата")
    return p.parse_args(argv)


async def amain(argv: list[str] | None = None) -> int:
    args = parse_args(argv)
    sem = asyncio.Semaphore(args.concurrency)

    async with httpx.AsyncClient(timeout=httpx.Timeout(args.search_timeout)) as searx, \
               httpx.AsyncClient(
                   headers={"User-Agent": "session-bench/0.1 (latency probe)"},
                   # Фактический общий лимит — asyncio.timeout в fetch_pages;
                   # это лишь верхний предохранитель для отдельной операции.
                   timeout=httpx.Timeout(args.budget + 1.0),
               ) as fetch_client:

        # Проверка доступности SearXNG до прогона.
        try:
            ping = await searx.get(f"{args.base}/search",
                                   params={"q": "test", "format": "json"},
                                   timeout=10.0)
            ping.raise_for_status()
        except httpx.HTTPError as exc:
            print(
                f"ОШИБКА: SearXNG недоступен по {args.base}: {exc}.\n"
                "Запустите: docker compose -f deploy/compose.yml up -d searxng",
                file=sys.stderr,
            )
            return 2

        async def guarded(i: int, q: str) -> QueryResult:
            async with sem:
                return await one_query(
                    searx, fetch_client, args.base, i, q, args.pages, args.budget
                )

        queries = [QUERIES[i % len(QUERIES)] for i in range(args.count)]
        print(f"Прогон {len(queries)} поисковых запросов к {args.base} ...")
        results = await asyncio.gather(*(guarded(i, q) for i, q in enumerate(queries)))

    summary = summarize(list(results))
    print(
        f"Поиск ok={summary['search_ok']}/{summary['queries']}  "
        f"p50={summary['search_s']['p50']:.3f} с p95={summary['search_s']['p95']:.3f} с"
    )
    if summary["pages_total"]:
        print(
            f"Страниц: {summary['pages_loaded']}/{summary['pages_total']} загружено, "
            f"{summary['pages_in_budget']} уложилось в {args.budget} с "
            f"({summary['pages_in_budget_ratio'] * 100:.0f} %)"
        )

    report = {
        "script": "search_latency.py",
        "base": args.base,
        "budget_s": args.budget,
        "pages_per_query": args.pages,
        "started_at": time.strftime("%Y-%m-%dT%H:%M:%S%z"),
        "summary": summary,
        "queries": [
            {
                "index": r.index,
                "query": r.query,
                "search_elapsed": r.search_elapsed,
                "search_ok": r.search_ok,
                "results_count": r.results_count,
                "fetch_elapsed": r.fetch_elapsed,
                "pages_in_budget": r.pages_in_budget,
                "fetch_timed_out": r.fetch_timed_out,
                "error": r.error,
                "pages": [p.__dict__ for p in r.pages],
            }
            for r in results
        ],
    }
    if args.out:
        out_path = Path(args.out)
        out_path.parent.mkdir(parents=True, exist_ok=True)
        out_path.write_text(json.dumps(report, ensure_ascii=False, indent=2))
        print(f"Сырые данные записаны: {out_path}")
    return 0


def main() -> int:
    try:
        return asyncio.run(amain())
    except KeyboardInterrupt:
        return 130


if __name__ == "__main__":
    raise SystemExit(main())
