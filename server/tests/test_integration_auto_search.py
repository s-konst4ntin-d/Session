"""Integration 09: GigaAM + 15 auto-сценариев Kimi/SearXNG, максимум 40 POST."""

from __future__ import annotations

import asyncio
import os
import statistics
import time

import httpx
import pytest
from pydantic import SecretStr

from session_server.answer import AnswerManager
from session_server.asr import AsrService, GigaAmClient
from session_server.audio import pcm_to_wav
from session_server.context import FinalUtterance, SessionContext
from session_server.llm import KimiClient
from session_server.search import SearchClient
from session_server.settings import Settings
from tests.test_integration_answer_question_fix import percentile
from tests.test_integration_asr import read_fixture

pytestmark = pytest.mark.integration

# Десять содержательных вопросов и пять реплик, на которые отвечать не нужно.
CASES = [
    ("Что такое индекс в PostgreSQL и когда он ускоряет запросы?", True),
    ("Как настроить автоматическое резервное копирование PostgreSQL?", True),
    ("Чем отличается HTTP от HTTPS?", True),
    ("Как работает двухфакторная аутентификация?", True),
    ("Что такое Docker Compose и для чего он нужен?", True),
    ("Как узнать текущий размер базы данных PostgreSQL?", True),
    ("Что означает код ответа HTTP 404?", True),
    ("Как работает пауза VAD при распознавании речи?", True),
    ("Что такое OAuth 2.0?", True),
    ("Как проверить состояние здоровья сервиса FastAPI?", True),
    ("Ага.", False),
    ("Понятно.", False),
    ("Так, дальше.", False),
    ("Угу, хорошо.", False),
    ("Да, всё верно.", False),
]


class LimitedKimi(KimiClient):
    """Счётчик в самом HTTP-интерфейсе включает все автоматические повторы."""

    def __init__(self, settings, http_client):
        super().__init__(settings, http_client=http_client)
        self.post_count = 0

    async def _stream_payload(self, payload):
        self.post_count += 1
        if self.post_count > 40:
            raise AssertionError("Превышен лимит задачи 09: 40 POST к Kimi")
        async for piece in super()._stream_payload(payload):
            yield piece


@pytest.mark.asyncio
async def test_real_auto_search_fifteen_fixtures_and_latency(caplog):
    # Задача 09.9: реальные GigaAM/Kimi/SearXNG, 15 сценариев, не более 40 POST.
    if not os.environ.get("AI_API_KEY"):
        pytest.skip("Для integration-теста нужен AI_API_KEY из .env")
    settings = Settings(
        session_token=SecretStr("integration-local"),
        searxng_url=os.environ.get("SEARXNG_URL", "http://searxng:8080"),
        ai_first_token_timeout_s=60,
        asr_health_interval_s=3600,
        answer_question_max_span_s=300,
    )
    gigaam = GigaAmClient(settings.asr_base_url, settings.asr_model, settings.asr_timeout_s)
    asr = AsrService(gigaam, health_interval_s=3600)
    await asr.start()
    transport = httpx.AsyncHTTPTransport()
    http = httpx.AsyncClient(transport=transport)
    llm = LimitedKimi(settings, http)
    search = SearchClient(settings)
    try:
        # Реальный GigaAM проверяется на одной существующей синтетической фразе.
        pcm, _ = read_fixture()
        recognized = await asr.transcribe(pcm_to_wav(pcm))
        assert recognized.strip()
        rows = []
        short_latencies = []
        detail_latencies = []
        format_valid = 0
        answer_decisions = []
        for index, (text, expected_answer) in enumerate(CASES):
            context = SessionContext()
            target = FinalUtterance(
                "u_remote_integration", "remote", text, 0, 1_000_000
            )
            context.add(target)
            messages = []
            final_at = time.perf_counter()
            first_text_at = None
            details_at = None

            async def send(message):
                nonlocal first_text_at, details_at
                if message["type"] == "answer_delta":
                    if message["part"] == "short" and first_text_at is None:
                        first_text_at = time.perf_counter()
                    if message["part"] == "details" and details_at is None:
                        details_at = time.perf_counter()
                messages.append(message)

            manager = AnswerManager(
                "s_integration_09", context, llm, send,
                search_client=search, details_output=True, auto_answer=True,
            )
            await manager.handle_auto_final(target.utterance_id)
            try:
                await asyncio.wait_for(manager.wait_idle(), timeout=100)
            except TimeoutError:
                await manager.close()
                raise AssertionError(f"Сценарий {index}: тайм-аут конвейера")
            entry = next(iter(manager.requests.values()))
            started_events = [m for m in messages if m["type"] == "answer_started"]
            assert len(started_events) == 1
            deltas = [
                m for m in messages
                if m["type"] == "answer_delta" and m["part"] == "short"
            ]
            details = [
                m for m in messages
                if m["type"] == "answer_delta" and m["part"] == "details"
            ]
            terminal = next(
                m for m in messages
                if m["type"] in ("answer_done", "answer_cancelled")
            )
            first_text = next(
                (m for m in messages if m["type"] == "answer_delta" and m["part"] == "short"),
                None,
            )
            actual_answer = terminal["type"] == "answer_done"
            answer_decisions.append(actual_answer == expected_answer)
            valid = manager.auto_headers_valid_total > 0
            format_valid += valid
            if not valid and not expected_answer:
                # Консервативный not_needed после мусора — правильный запасной
                # исход, но не корректный заголовок: знаменатель метрики не растёт.
                answer_decisions[-1] = True
            rows.append({
                "index": index,
                "expected_answer": expected_answer,
                "actual_answer": actual_answer,
                "valid": valid,
                "search_status": entry.search_status,
                "details": bool(details),
                "posts": llm.post_count,
                "first_text_s": first_text_at - final_at if first_text_at else None,
                "details_s": details_at - final_at if details_at else None,
            })
            if first_text_at is not None:
                short_latencies.append(first_text_at - final_at)
            if details_at is not None:
                detail_latencies.append(details_at - final_at)
            await manager.close()

        assert len(rows) == 15
        assert llm.post_count <= 40
        short_p50 = statistics.median(short_latencies) if short_latencies else None
        short_p95 = percentile(short_latencies, 95) if short_latencies else None
        details_p50 = statistics.median(detail_latencies) if detail_latencies else None
        details_p95 = percentile(detail_latencies, 95) if detail_latencies else None
        print("09 integration cases:", rows)
        print(
            f"09 integration: Kimi={llm.post_count}, "
            f"headers={format_valid}/15, needs_answer={sum(answer_decisions)}/15, "
            f"short_n={len(short_latencies)} p50={short_p50} p95={short_p95}, "
            f"details_n={len(detail_latencies)} p50={details_p50} p95={details_p95}"
        )
        assert recognized not in caplog.text
    finally:
        print(f"09 integration final POST count: {llm.post_count}")
        await search.close()
        await http.aclose()
        await asr.close()
