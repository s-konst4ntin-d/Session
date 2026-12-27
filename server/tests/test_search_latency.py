"""Тесты извлечения текста и сводки search_latency (задача 02, без сети).

Проверяют пункты задания: извлечение текста из HTML и подсчёт доли страниц,
уложившихся в общий тайм-аут 2,5 с (PLAN.md «Этап 2. Поиск»).
"""

from __future__ import annotations

import asyncio
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent.parent / "bench"))

import httpx
import pytest

from search_latency import PageResult, QueryResult, extract_text, fetch_pages, summarize


def test_extract_text_strips_tags_and_scripts():
    # Задание 02 п. 3: извлечение текста из загруженной страницы.
    html = """
    <html><head><style>body{color:red}</style>
    <script>var x = 1;</script></head>
    <body><h1>Настройка пула соединений</h1>
    <p>Оптимальный размер пула зависит от нагрузки.</p></body></html>
    """
    text = extract_text(html)
    assert "Настройка пула соединений" in text
    assert "Оптимальный размер пула" in text
    assert "var x" not in text
    assert "color:red" not in text


def test_extract_text_respects_limit():
    html = "<body><p>" + "слово " * 5000 + "</p></body>"
    assert len(extract_text(html, limit=100)) <= 100


def test_summarize_counts_pages_in_budget():
    # Задание 02 п. 3: доля страниц, уложившихся в общий тайм-аут 2,5 с.
    r1 = QueryResult(index=0, query="q1", search_ok=True, search_elapsed=0.5,
                     fetch_elapsed=1.0, pages_in_budget=2,
                     pages=[PageResult(url="a", ok=True, elapsed=0.4, chars=100),
                            PageResult(url="b", ok=True, elapsed=0.5, chars=200),
                            PageResult(url="c", timed_out=True, error="budget exhausted")])
    r2 = QueryResult(index=1, query="q2", search_ok=True, search_elapsed=1.5,
                     fetch_elapsed=2.5, pages_in_budget=1,
                     pages=[PageResult(url="d", ok=True, elapsed=0.9, chars=50)])
    s = summarize([r1, r2])
    assert s["queries"] == 2
    assert s["search_ok"] == 2
    assert s["pages_total"] == 4
    assert s["pages_loaded"] == 3
    assert s["pages_in_budget"] == 3
    assert s["pages_in_budget_ratio"] == 0.75
    assert s["search_s"]["p50"] == 1.0


@pytest.mark.asyncio
async def test_fetch_pages_enforces_common_budget_and_parallelism():
    # Задание 02 п. 3: 3 страницы грузятся параллельно с общим лимитом 2,5 с.
    async def handler(request: httpx.Request) -> httpx.Response:
        delay = {"fast": 0.15, "error": 0.10, "slow": 1.0}[request.url.host]
        await asyncio.sleep(delay)
        status = 403 if request.url.host == "error" else 200
        return httpx.Response(status, text="<html><body>текст страницы</body></html>")

    transport = httpx.MockTransport(handler)
    async with httpx.AsyncClient(transport=transport) as client:
        started = time.perf_counter()
        pages, elapsed, timed_out = await fetch_pages(
            client, ["http://fast/", "http://error/", "http://slow/"], budget=0.25
        )
    assert timed_out
    assert elapsed < 0.8  # slow=1 с отменён общим дедлайном, а не дожидается завершения
    assert len(pages) == 3
    assert pages[0].ok and not pages[0].timed_out
    assert not pages[1].ok and not pages[1].timed_out  # HTTP 403 не считается успехом
    assert pages[2].timed_out and not pages[2].ok
    in_budget = sum(p.ok and not p.timed_out and p.elapsed <= 0.25 for p in pages)
    assert in_budget == 1


@pytest.mark.asyncio
async def test_fetch_pages_finishes_before_deadline():
    # Задание 02 п. 3: успешные ответы до deadline учитываются без ложного тайм-аута.
    async def handler(request: httpx.Request) -> httpx.Response:
        await asyncio.sleep(0.08)
        return httpx.Response(200, text="<html><body>готово</body></html>")

    transport = httpx.MockTransport(handler)
    async with httpx.AsyncClient(transport=transport) as client:
        pages, elapsed, timed_out = await fetch_pages(
            client, ["http://a/", "http://b/", "http://c/"], budget=1.0
        )
    assert not timed_out
    assert elapsed < 0.5  # параллельно, а не 3 × 0,08 с последовательно
    assert all(page.ok for page in pages)
    assert all(page.elapsed < 1.0 for page in pages)
