"""Тесты сводки llm_latency (задача 02, без сети).

Проверяют пункт задания: метрики TTFT/полного времени/токенов в секунду,
p50/p95 и доля корректного JSON для структурированного режима
(PLAN.md «Этап 0. Kimi», «Этап 2. Автоответ»).
"""

from __future__ import annotations

import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent.parent / "bench"))

import httpx
import pytest

from llm_latency import (
    RunResult,
    build_context,
    generation_rates,
    parse_onecall_header,
    stream_chat,
    summarize,
    update_onecall_timing,
)


def test_summarize_short_mode_stats():
    # Задание 02 п. 1: TTFT, полное время, токенов/с, p50/p95.
    runs = [
        RunResult(index=i, question="q", ttft=0.5 + 0.1 * i, total=2.0 + 0.2 * i,
                  tokens_out=50 + 5 * i, ok=True, tok_per_s=25.0)
        for i in range(10)
    ]
    runs.append(RunResult(index=99, question="q", ok=False, error="HTTP 500"))
    s = summarize(runs)
    assert s["requests"] == 11
    assert s["ok"] == 10
    assert s["errors"] == 1
    assert abs(s["ttft_s"]["p50"] - 0.95) < 1e-9
    assert s["total_s"]["max"] == 3.8
    assert s["tokens_per_s"]["p50"] == 25.0
    assert s["tokens_per_s"]["p95"] == 25.0
    assert "json_valid_ratio" not in s


def test_generation_rates_use_usage_and_exclude_ttft():
    # Задание 02 п. 1: реальные токены из usage, а не число SSE-кусков;
    # скорость считается только после TTFT, reasoning отделён.
    run = RunResult(
        index=0, question="q", ttft=1.0, total=3.0,
        usage={"completion_tokens": 120,
               "completion_tokens_details": {"reasoning_tokens": 20}},
    )
    visible, completion = generation_rates(run)
    assert visible == pytest.approx(50.0)
    assert completion == pytest.approx(60.0)


def test_generation_rates_reject_buffered_sse_burst():
    # Задание 02 п. 1: пакетный SSE за 1 мс не должен давать фиктивные ток/с.
    run = RunResult(index=0, question="q", ttft=2.0, total=2.001,
                    usage={"completion_tokens": 200})
    assert generation_rates(run) == (None, None)


@pytest.mark.asyncio
async def test_stream_chat_parses_sse_usage_and_json():
    # Задание 02 п. 1: разбор SSE, TTFT, usage и JSON-режима без сети.
    events = [
        {"choices": [{"delta": {"reasoning_content": "думаю"}}]},
        {"choices": [{"delta": {"content": '{"needs_answer":true,'}}]},
        {"choices": [{"delta": {"content": '"question":"q","needs_search":false,"search_query":""}'}}]},
        {"choices": [], "usage": {"completion_tokens": 12,
                                  "completion_tokens_details": {"reasoning_tokens": 2}}},
    ]
    body = "".join(f"data: {json.dumps(event)}\n\n" for event in events) + "data: [DONE]\n\n"
    transport = httpx.MockTransport(lambda request: httpx.Response(
        200, headers={"content-type": "text/event-stream"}, text=body
    ))
    async with httpx.AsyncClient(transport=transport) as client:
        result = await stream_chat(
            client, "http://test/v1", "kimi-test", [], 100, 0, "q", use_json_mode=True
        )
    assert result.ok
    assert result.json_ok
    assert result.ttft is not None
    assert result.reasoning_tokens_out == 1
    assert result.usage["completion_tokens"] == 12
    assert result.response_format_supported


def test_summarize_struct_mode_json_ratio():
    # Задание 02 п. 1: доля корректного JSON в структурированном режиме.
    runs = [
        RunResult(index=0, question="q", ttft=0.4, total=1.5, ok=True,
                  json_ok=True, response_format_supported=True),
        RunResult(index=1, question="q", ttft=0.6, total=1.7, ok=True,
                  json_ok=True, response_format_supported=True),
        RunResult(index=2, question="q", ttft=0.5, total=1.6, ok=True,
                  json_ok=False, response_format_supported=True),
    ]
    s = summarize(runs)
    assert s["json_valid_count"] == "2/3"
    assert abs(s["json_valid_ratio"] - 2 / 3) < 1e-9
    assert s["response_format_supported"] is True


def test_build_context_size():
    # Задание 02 п. 1: контекст 2–3 тыс. токенов (грубо 3,5 символа на токен).
    context = build_context()
    chars = sum(len(m["content"]) for m in context)
    tokens_est = chars / 3.5
    assert 1500 < tokens_est < 4500, f"контекст ~{tokens_est:.0f} токенов вне диапазона"
    roles = {m["role"] for m in context}
    assert roles == {"user", "assistant"}


def test_onecall_header_and_stream_timings():
    # Задача 04b п. 4: конец заголовка и TTFT ответа замеряются раздельно.
    run = RunResult(index=0, question="q")
    text = 'AUTO/1 {"needs_answer":true,"needs_search":false,"search_query":""}'
    update_onecall_timing(run, text[:-1], 0.8)
    assert run.header_done is None
    update_onecall_timing(run, text + "\n", 1.0)
    update_onecall_timing(run, text + "\n ", 1.1)
    assert run.answer_ttft is None
    update_onecall_timing(run, text + "\n Краткий ответ.", 1.2)
    assert run.header_done == 1.0
    assert run.answer_ttft == 1.2
    negative = RunResult(index=1, question="Ага.")
    update_onecall_timing(negative, run_text(text).replace("true", "false").split("\n")[0], 0.9)
    assert negative.header_done == 0.9
    assert parse_onecall_header(run_text(text)) == {
        "needs_answer": True, "needs_search": False, "search_query": ""
    }
    assert parse_onecall_header("не заголовок") is None


def run_text(header: str) -> str:
    return header + "\nОтвет"


@pytest.mark.asyncio
async def test_stream_chat_onecall_validates_header_and_negative_label():
    # Задача 04b п. 4: needs_answer=false разбирается из служебного заголовка.
    events = [
        {"choices": [{"delta": {"content": 'AUTO/1 {"needs_answer":false,'}}]},
        {"choices": [{"delta": {"content": '"needs_search":false,"search_query":""}\n'}}]},
        {"choices": [], "usage": {"completion_tokens": 18}},
    ]
    body = "".join(f"data: {json.dumps(event)}\n\n" for event in events) + "data: [DONE]\n\n"
    transport = httpx.MockTransport(lambda request: httpx.Response(
        200, headers={"content-type": "text/event-stream"}, text=body
    ))
    async with httpx.AsyncClient(transport=transport) as client:
        result = await stream_chat(
            client, "http://test/v1", "kimi-test", [], 100, 0, "Ага.", onecall=True
        )
    result.expected_needs_answer = False
    summary = summarize([result])
    assert result.header_ok
    assert result.header["needs_answer"] is False
    assert result.header_done is not None
    assert result.answer_ttft is None
    assert summary["header_valid_count"] == "1/1"
    assert summary["no_answer_correct_count"] == "1/1"
