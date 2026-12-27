"""Integration 06b: реальные GigaAM + Kimi, ровно 10 запросов к LLM."""

from __future__ import annotations

import asyncio
import os
import re
import statistics
import time

import pytest
from pydantic import SecretStr

from session_server.answer import AnswerManager
from session_server.asr import AsrService, GigaAmClient
from session_server.context import FinalUtterance, SessionContext
from session_server.llm import KimiClient
from session_server.protocol import RequestAnswer
from session_server.settings import Settings
from tests.test_integration_asr import read_fixture

pytestmark = pytest.mark.integration


def percentile(values: list[float], percent: int) -> float:
    ordered = sorted(values)
    rank = (len(ordered) - 1) * percent / 100
    low = int(rank)
    high = min(low + 1, len(ordered) - 1)
    return ordered[low] + (ordered[high] - ordered[low]) * (rank - low)


@pytest.mark.asyncio
async def test_real_dialog_answers_remote_question_and_ttft_ten_requests(caplog):
    # Задача 06b.7: GigaAM → финал вопроса, mic-контекст, 10 Kimi, TTFT p50/p95.
    if not os.environ.get("AI_API_KEY"):
        pytest.skip("Для integration-теста нужен AI_API_KEY из .env")
    pcm, _ = read_fixture()
    settings = Settings(
        session_token=SecretStr("integration-local"),
        ai_first_token_timeout_s=60,
        asr_health_interval_s=3600,
        answer_question_max_span_s=300,
    )
    gigaam = GigaAmClient(settings.asr_base_url, settings.asr_model, settings.asr_timeout_s)
    asr = AsrService(gigaam, health_interval_s=3600)
    await asr.start()
    llm = KimiClient(settings)
    try:
        # ASR вызывается напрямую ровно один раз; WebSocket-клиент проверен offline.
        from session_server.audio import pcm_to_wav

        recognized = await asr.transcribe(pcm_to_wav(pcm))
        assert recognized.strip()
        context = SessionContext()
        context.add(FinalUtterance("u_remote_question", "remote", recognized, 0, 1_000_000))
        context.add(FinalUtterance("u_mic_wait", "mic", "так, секунду", 2_000_000, 2_500_000))
        messages = []
        latencies = []
        started_at = 0.0
        current_request = 0

        async def send(message: dict) -> None:
            messages.append(message)
            if message["type"] == "answer_delta" and len(latencies) < current_request + 1:
                latencies.append(time.perf_counter() - started_at)

        manager = AnswerManager("s_integration_06b", context, llm, send)
        answers = []
        try:
            for index in range(10):
                current_request = index
                before = len(messages)
                started_at = time.perf_counter()
                await manager.handle(
                    RequestAnswer(
                        session_id="s_integration_06b",
                        request_id=f"r_06b_{index:02d}",
                    )
                )
                active = manager.active
                assert active is not None and active.task is not None
                await asyncio.wait_for(active.task, timeout=90)
                events = messages[before:]
                errors = [event for event in events if event["type"] == "error"]
                assert not errors
                answer = next(
                    event["short"] for event in events if event["type"] == "answer_done"
                )
                answers.append(answer)
        finally:
            await manager.close()
        normalized_mic = re.sub(r"[^а-яё ]", "", "так, секунду".lower()).strip()
        topical = re.compile(r"готов|срок|когда|время|дат|завтра|сегодня", re.IGNORECASE)
        assert len(latencies) == 10
        assert all(
            re.sub(r"[^а-яё ]", "", answer.lower()).strip() != normalized_mic
            for answer in answers
        )
        topical_count = sum(bool(topical.search(answer)) for answer in answers)
        assert topical_count >= 8
        p50 = statistics.median(latencies)
        p95 = percentile(latencies, 95)
        # Без активного remote ожидания быть не должно: сравнение с задачей 06
        # допускает только обычную сетевую вариативность, не +2 с.
        print(
            f"06b integration: GigaAM=1, Kimi=10, topical={topical_count}/10, "
            f"TTFT p50={p50:.4f}s p95={p95:.4f}s"
        )
        # Проверка журналов — только метрики, без распознанного текста/ответов.
        log = caplog.text
        assert recognized not in log and "так, секунду" not in log
        assert all(answer not in log for answer in answers)
    finally:
        await llm.close()
        await asr.close()
