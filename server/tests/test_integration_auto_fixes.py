"""Integration 09b: реальные Kimi и SearXNG, не более 15 POST к Kimi.

5 сценариев «вопрос → автоответ → ага/понятно» (Kimi вызывается один раз на
сценарий, «ага» — ни разу) и 3 сценария «горячая клавиша + подробности»
(краткий ответ + подробности = 2 POST). Нужны AI_API_KEY и SEARXNG_URL.
"""

from __future__ import annotations

import asyncio
import logging
import os
import time

import httpx
import pytest

from session_server.answer import AnswerManager
from session_server.context import FinalUtterance, SessionContext
from session_server.llm import KimiClient
from session_server.protocol import RequestAnswer
from session_server.search import SearchClient
from session_server.settings import Settings

pytestmark = pytest.mark.integration

POST_LIMIT = 15
AUTO_CASES = [
    ("Что такое индекс в PostgreSQL и когда он ускоряет запросы?", "Ага."),
    ("Чем отличается HTTP от HTTPS?", "Понятно."),
    ("Как работает двухфакторная аутентификация?", "Так."),
    ("Что такое Docker Compose и для чего он нужен?", "Угу, хорошо."),
    ("Что означает код ответа HTTP 404?", "Да, ясно."),
]
HOTKEY_CASES = [
    "Какой срок исковой давности установлен Гражданским кодексом России?",
    "Какой размер МРОТ в России сейчас?",
    "Что такое статья 51 Конституции Российской Федерации?",
]


class LimitedKimi(KimiClient):
    """Счётчик в HTTP-интерфейсе учитывает все повторы."""

    def __init__(self, settings, http_client):
        super().__init__(settings, http_client=http_client)
        self.post_count = 0

    async def _stream_payload(self, payload):
        self.post_count += 1
        if self.post_count > POST_LIMIT:
            raise AssertionError(f"Превышен лимит задачи 09b: {POST_LIMIT} POST к Kimi")
        async for piece in super()._stream_payload(payload):
            yield piece


def make_manager(llm, search, context, messages, *, details, auto):
    async def send(message):
        messages.append(message)

    return AnswerManager(
        "s_integration_09b", context, llm, send,
        search_client=search, details_output=details, auto_answer=auto,
    )


@pytest.mark.asyncio
async def test_real_short_reply_after_answer_and_hotkey_details(caplog):
    # Задача 09b.6: 5 «вопрос → ответ → ага» и 3 «hotkey + подробности», ≤15 POST.
    if not os.environ.get("AI_API_KEY"):
        pytest.skip("Для integration-теста нужен AI_API_KEY из .env")
    if not os.environ.get("SEARXNG_URL"):
        pytest.skip("Для integration-теста нужен SEARXNG_URL (SearXNG dev-compose)")
    caplog.set_level(logging.INFO, logger="session_server")
    settings = Settings(
        searxng_url=os.environ["SEARXNG_URL"],
        ai_first_token_timeout_s=60,
        answer_question_max_span_s=300,
    )
    http = httpx.AsyncClient()
    llm = LimitedKimi(settings, http)
    search = SearchClient(settings)
    questions = [text for text, _ in AUTO_CASES] + HOTKEY_CASES
    auto_rows, hotkey_rows = [], []
    try:
        for index, (question, reply) in enumerate(AUTO_CASES):
            context = SessionContext()
            context.add(FinalUtterance("u_remote_1", "remote", question, 0, 1_000_000))
            messages: list[dict] = []
            manager = make_manager(llm, search, context, messages, details=False, auto=True)
            await manager.handle_auto_final("u_remote_1")
            await asyncio.wait_for(manager.wait_idle(), timeout=100)
            terminal = messages[-1]
            posts_after_answer = llm.post_count
            count = len(messages)
            context.add(FinalUtterance("u_remote_2", "remote", reply, 2_000_000, 2_500_000))
            await manager.handle_auto_final("u_remote_2")
            await manager.wait_idle()
            assert terminal["type"] == "answer_done" and terminal["short"].strip(), index
            assert llm.post_count == posts_after_answer, f"сценарий {index}: «ага» вызвал Kimi"
            assert len(messages) == count, f"сценарий {index}: после «ага» появились события"
            assert [m["type"] for m in messages].count("answer_started") == 1
            auto_rows.append({"index": index, "posts": posts_after_answer, "short_len": len(terminal["short"])})
            await manager.close()

        for index, question in enumerate(HOTKEY_CASES):
            context = SessionContext()
            context.add(FinalUtterance("u_remote_1", "remote", question, 0, 1_000_000))
            messages = []
            first_short = first_details = None
            started_at = time.perf_counter()

            async def send(message, _messages=messages):
                nonlocal first_short, first_details
                now = time.perf_counter() - started_at
                if message["type"] == "answer_delta":
                    if message["part"] == "short" and first_short is None:
                        first_short = now
                    if message["part"] == "details" and first_details is None:
                        first_details = now
                _messages.append(message)

            manager = AnswerManager(
                "s_integration_09b", context, llm, send,
                search_client=search, details_output=True, auto_answer=False,
            )
            await manager.handle(RequestAnswer(session_id="s_integration_09b", request_id=f"r_hotkey_{index}"))
            await asyncio.wait_for(manager.wait_idle(), timeout=100)
            kinds = [m["type"] for m in messages]
            assert messages[0]["type"] == "answer_started" and messages[0]["trigger"] == "hotkey"
            statuses = [m["status"] for m in messages if m["type"] == "search_status"]
            assert statuses and statuses[0] == "started", (index, statuses)
            assert statuses[-1] in ("completed", "empty"), (index, statuses)
            assert "sources" in kinds
            done = messages[-1]
            assert done["type"] == "answer_done" and done["short"].strip(), index
            sources = next(m for m in messages if m["type"] == "sources")["items"]
            hotkey_rows.append({
                "index": index,
                "status": statuses[-1],
                "sources": len(sources),
                "has_details": bool(done.get("details")),
                "short_s": round(first_short, 2) if first_short else None,
                "details_s": round(first_details, 2) if first_details else None,
                "posts": llm.post_count,
            })
            await manager.close()

        print("09b auto rows:", auto_rows)
        print("09b hotkey rows:", hotkey_rows)
        print(f"09b integration: Kimi POST={llm.post_count} (лимит {POST_LIMIT})")
        assert llm.post_count <= POST_LIMIT
        assert sum(row["has_details"] for row in hotkey_rows) >= 2
        # В журнал не попал текст разговора (вопросы и ответы).
        assert not any(question in caplog.text for question in questions)
    finally:
        print(f"09b integration final POST count: {llm.post_count}")
        await search.close()
        await http.aclose()
