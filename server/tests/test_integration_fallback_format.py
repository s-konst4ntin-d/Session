"""Integration 19.2.5: формат AUTO/1 у kimi-k2.5 с reasoning_effort=none, ровно 10 запросов.

Лимит шлюза — 20 запросов на всю задачу. Нужен ключ шлюза: AI_FALLBACK_API_KEY или
AI_API_KEY (через env_file dev-compose; значение нигде не выводится). Запуск:
docker compose -f compose.dev.yml run --rm py uv run pytest -m integration tests/test_integration_fallback_format.py
"""

from __future__ import annotations

import os

import pytest
from pydantic import SecretStr

from session_server.auto_header import AutoHeaderParser
from session_server.context import FinalUtterance
from session_server.llm import KimiClient
from session_server.settings import Settings

pytestmark = pytest.mark.integration

GATEWAY = "https://llm-gateway.example.com/v1"
REQUESTS = 10
QUESTIONS = [
    ("Что такое индекс в PostgreSQL и когда он ускоряет запросы?", True),
    ("Какой срок исковой давности установлен Гражданским кодексом России?", True),
    ("Как решения КС РФ и ВС РФ влияют на толкование экологических норм?", True),
    ("Чем отличается HTTP от HTTPS?", True),
    ("Что такое Docker Compose и для чего он нужен?", True),
    ("Расскажите, как вы проводите код-ревью в команде?", True),
    ("Как у вас дела?", True),
    ("Ага, понятно.", False),
    ("Угу, хорошо.", False),
    ("Да, ясно.", False),
]


@pytest.mark.asyncio
async def test_kimi_k25_without_reasoning_keeps_auto_format():
    # 19.2.5: AUTO/1 корректен у запасной модели (kimi-k2.5, reasoning_effort=none).
    key = os.environ.get("AI_FALLBACK_API_KEY") or os.environ.get("AI_API_KEY")
    if not key:
        pytest.skip("Нужен ключ шлюза: AI_FALLBACK_API_KEY или AI_API_KEY")
    settings = Settings(
        _env_file=None,
        ai_api_base=GATEWAY,
        ai_api_key=SecretStr(key),
        ai_model="kimi-k2.5",
        ai_extra_body={"reasoning_effort": "none"},
        ai_fallback_model="",
        ai_first_token_timeout_s=60,
    )
    client = KimiClient(settings)
    valid = 0
    try:
        assert len(QUESTIONS) == REQUESTS
        for text, needs_answer in QUESTIONS:
            utterance = FinalUtterance("u_remote_1", "remote", text, 0, 1_000_000)
            parser = AutoHeaderParser()
            body = ""
            stream = client.stream_auto((utterance,), utterance)
            try:
                async for piece in stream:
                    header, delta = parser.feed(piece)
                    body += delta
                header = parser.finish()
            finally:
                await stream.aclose()
            if header.needs_answer == needs_answer and (not needs_answer or body.strip()):
                valid += 1
    finally:
        await client.close()
    assert valid == REQUESTS
