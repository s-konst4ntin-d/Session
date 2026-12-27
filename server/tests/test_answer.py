"""Offline-проверки задачи 06: hotkey Kimi, отмена и дедупликация."""

from __future__ import annotations

import asyncio
import json
import logging
from pathlib import Path

import httpx
import pytest
from fastapi.testclient import TestClient
from pydantic import SecretStr
from starlette.websockets import WebSocketDisconnect

from session_server.answer import AnswerManager
from session_server.app import create_app
from session_server.asr import AsrService
from session_server.context import FinalUtterance, SessionContext
from session_server.llm import KimiClient, LlmEmpty, LlmError, LlmTimeout
from session_server.protocol import RequestAnswer
from session_server.settings import Settings
from tests.test_session_server import FakeAsrClient, FakeVad


class FakeStream:
    def __init__(self, streams=(), error=None) -> None:
        self.streams = list(streams)
        self.error = error
        self.calls: list[tuple[tuple, FinalUtterance]] = []
        self.started = 0
        self.cancelled = 0

    async def stream(self, context, utterance):
        self.calls.append((context, utterance))
        index = min(self.started, max(0, len(self.streams) - 1))
        self.started += 1
        if self.error is not None:
            raise self.error
        pieces = self.streams[index] if self.streams else []
        for piece in pieces:
            if isinstance(piece, BaseException):
                raise piece
            if isinstance(piece, asyncio.Event):
                await piece.wait()
            else:
                yield piece


def utterance(identifier="u_remote_1", source="remote", text="Когда будет готово?"):
    return FinalUtterance(identifier, source, text, 0, 20_000)


def request(identifier="r_1", utterance_id=None):
    data = {"type": "request_answer", "session_id": "s_A", "request_id": identifier}
    if utterance_id is not None:
        data["utterance_id"] = utterance_id
    return RequestAnswer.model_validate(data)


def manager(stream: FakeStream):
    context = SessionContext()
    context.add(utterance())
    messages = []

    async def send(message):
        messages.append(message)

    answers = AnswerManager("s_A", context, stream, send, history_limit=4)
    return answers, messages


@pytest.mark.asyncio
async def test_short_stream_started_deltas_done_and_latest_remote():
    # Задача 06.3: started → content-only short deltas → done, concat сохраняет байты.
    stream = FakeStream([["Готовим ", "к завтрашнему дню."]])
    answers, messages = manager(stream)
    await answers.handle(request())
    await answers.active.task
    assert [m["type"] for m in messages] == [
        "answer_started", "answer_delta", "answer_delta", "answer_done"
    ]
    assert [m["seq"] for m in messages if m["type"] == "answer_delta"] == [0, 1]
    assert messages[-1]["short"] == "Готовим к завтрашнему дню."
    assert messages[0]["trigger"] == "hotkey"
    assert messages[0]["utterance_id"] == "u_remote_1"
    assert stream.calls[0][0][-1].utterance_id == "u_remote_1"


@pytest.mark.asyncio
async def test_explicit_mic_or_unknown_utterance_is_rejected():
    # Протокол §3.1: hotkey работает только по финальной remote-реплике.
    stream = FakeStream()
    answers, messages = manager(stream)
    answers.context.add(utterance("u_mic_1", "mic", "Завтра"))
    await answers.handle(request(utterance_id="u_mic_1"))
    await answers.handle(request("r_2", "u_unknown"))
    assert [m["code"] for m in messages] == ["utterance_not_found", "utterance_not_found"]
    assert stream.calls == []


@pytest.mark.asyncio
async def test_new_request_cancels_old_stream_before_started():
    # Задача 06.4/протокол: cancelled(superseded) строго до started нового ID.
    gate = asyncio.Event()
    stream = FakeStream()
    async def old_stream(context, utterance):
        stream.calls.append((context, utterance))
        stream.started += 1
        yield "не завершён"
        await gate.wait()
    async def new_stream(context, utterance):
        stream.calls.append((context, utterance))
        stream.started += 1
        yield "Новый ответ."
    stream.streams = []
    stream.stream = old_stream
    answers, messages = manager(stream)
    await answers.handle(request("r_old"))
    await asyncio.sleep(0)
    answers.context.add(utterance("u_remote_2", "remote", "А новый вопрос?"))
    stream.stream = new_stream
    await answers.handle(request("r_new", "u_remote_2"))
    await answers.active.task
    types = [m["type"] for m in messages]
    assert types[0] == "answer_started"
    cancelled_index = types.index("answer_cancelled")
    assert types[cancelled_index + 1] == "answer_started"
    assert not any(
        m["type"] == "answer_done" and m["request_id"] == "r_old" for m in messages
    )
    assert messages[cancelled_index]["request_id"] == "r_old"
    assert messages[cancelled_index]["reason"] == "superseded"
    assert stream.started == 2


@pytest.mark.asyncio
async def test_same_utterance_new_request_in_progress_does_not_generate():
    # Дедупликация по utterance_id: новый request_id во время генерации отклоняется.
    gate = asyncio.Event()
    stream = FakeStream([[gate]])
    answers, messages = manager(stream)
    await answers.handle(request("r_1"))
    await asyncio.sleep(0)
    await answers.handle(request("r_2"))
    assert stream.started == 1
    assert messages[-1]["code"] == "request_in_progress"
    gate.set()
    await answers.active.task


@pytest.mark.asyncio
async def test_identical_replay_running_and_completed_and_conflicting_id():
    # Протокол §3.1: идентичный request_id не создаёт новый вызов, конфликт — ошибка.
    stream = FakeStream([["Ответ."]])
    answers, messages = manager(stream)
    first = request()
    await answers.handle(first)
    await answers.active.task
    await answers.handle(first)
    assert stream.started == 1
    assert messages[-1]["type"] == "answer_done" and messages[-1]["short"] == "Ответ."
    await answers.handle(request(utterance_id="u_remote_1"))
    assert messages[-1]["code"] == "duplicate_request"
    assert stream.started == 1


@pytest.mark.asyncio
async def test_empty_visible_answer_retries_once_then_llm_empty():
    # Задача 06.1: пустой content повторяется один раз, reasoning не принимается.
    stream = FakeStream([[], []])
    answers, messages = manager(stream)
    await answers.handle(request())
    await answers.active.task
    assert stream.started == 2
    assert messages[-1]["code"] == "llm_empty" and messages[-1]["retryable"]


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "error,code", [(LlmTimeout(), "llm_timeout"), (LlmError(), "llm_unavailable")]
)
async def test_llm_errors_have_request_id_and_safe_message(error, code):
    # Задача 06.7: ошибки сети/тайм-аута → error с request_id, без stack trace.
    stream = FakeStream(error=error)
    answers, messages = manager(stream)
    await answers.handle(request())
    await answers.active.task
    assert messages[-1]["type"] == "error" and messages[-1]["code"] == code
    assert messages[-1]["request_id"] == "r_1"
    assert messages[-1]["retryable"]


@pytest.mark.asyncio
async def test_stop_cancels_generation_and_no_late_done():
    # Протокол §3.1: stop отменяет активный HTTP-поток с reason=stop.
    gate = asyncio.Event()
    stream = FakeStream([[gate]])
    answers, messages = manager(stream)
    await answers.handle(request())
    task = answers.active.task
    await answers.cancel_active(reason="stop", emit=True)
    await asyncio.gather(task, return_exceptions=True)
    assert task.cancelled()
    assert answers.active is None
    assert any(m["type"] == "answer_cancelled" and m["reason"] == "stop" for m in messages)
    await answers.close()


@pytest.mark.asyncio
async def test_logs_have_no_prompt_context_answer_or_api_key(caplog):
    # Задача 06.7: журнал только ID/метрики/класс ошибки, не текст/подсказка/ключ.
    secret = "offline-test-secret"
    caplog.set_level(logging.INFO)
    stream = FakeStream([["Секретный текст ответа"]])
    answers, messages = manager(stream)
    await answers.handle(request())
    await answers.active.task
    log = caplog.text
    assert secret not in log and "Секретный текст ответа" not in log
    assert "Когда будет готово?" not in log and "поуэрпоинт" not in log


@pytest.mark.asyncio
async def test_kimi_sse_content_only_and_payload_no_auto_header():
    # Задача 06.1: OpenAI stream, max_tokens>=1000, reasoning_content не попадает наружу.
    key = "offline-key-not-secret"
    captured = {}
    lines = [
        'data: {"choices":[{"delta":{"reasoning_content":"скрыто"}}]}',
        'data: {"choices":[{"delta":{"content":"Первый "}}]}',
        'data: {"choices":[{"delta":{"content":"ответ."}}]}',
        "data: [DONE]",
    ]

    def handler(http_request):
        captured["json"] = json.loads(http_request.content)
        captured["authorization"] = http_request.headers.get("authorization")
        return httpx.Response(200, text="\n".join(lines))

    http = httpx.AsyncClient(transport=httpx.MockTransport(handler))
    settings = Settings(
        session_token=SecretStr("test"),
        ai_api_key=SecretStr(key),
        ai_model="kimi-k2.5",
        ai_max_tokens=1500,
    )
    client = KimiClient(settings, http_client=http)
    item = utterance()
    pieces = [piece async for piece in client.stream((item,), item)]
    assert pieces == ["Первый ", "ответ."]
    assert captured["json"]["model"] == "kimi-k2.5"
    assert captured["json"]["max_tokens"] == 1500
    assert captured["json"]["stream"] is True
    assert "AUTO/1" not in captured["json"]["messages"][0]["content"]
    assert captured["authorization"] == f"Bearer {key}"
    await http.aclose()


@pytest.mark.asyncio
async def test_terminal_history_is_bounded():
    # Все буферы ограничены: история терминалов не растёт бесконечно.
    stream = FakeStream([["Ответ."]])
    answers, _ = manager(stream)
    for index in range(8):
        await answers.handle(request(f"r_{index}"))
        await answers.active.task
    assert len(answers.requests) == answers.history_limit
    await answers.close()


def test_websocket_request_answer_uses_session_context():
    # Задача 06.3: аудио → финал в контексте → request_answer → потоковый ответ.
    stream = FakeStream([["Отвечу ", "завтра."]])
    asr = AsrService(FakeAsrClient())
    asr.status = "ready"
    app = create_app(
        Settings(
            session_token=SecretStr("offline-token"), frame_ms=40, vad_pause_remote_ms=700
        ),
        asr_service=asr,
        model_factory=lambda: FakeVad([0.9] * 10 + [0.0] * 26),
        answer_client=stream,
    )
    with TestClient(app) as client:
        with client.websocket_connect(
            "/ws", headers={"Authorization": "Bearer offline-token"}
        ) as ws:
            from session_server.protocol import pack_audio_frame

            ws.send_json({"type": "hello", "version": 1, "client": "answer-test"})
            session_id = ws.receive_json()["session_id"]
            ws.receive_json()  # asr_status
            ws.send_json({"type": "start", "session_id": session_id})
            for seq in range(26):
                ws.send_bytes(pack_audio_frame(
                    "remote", seq, seq * 40_000, b"\x01\x00" * 640
                ))
            while True:
                event = ws.receive_json()
                if event["type"] == "transcript_final":
                    break
                assert event["type"] != "error"
            ws.send_json({
                "type": "request_answer", "session_id": session_id, "request_id": "r_1"
            })
            events = []
            while True:
                event = ws.receive_json()
                events.append(event)
                if event["type"] == "answer_done":
                    break
                assert event["type"] != "error"
            assert events[0]["type"] == "answer_started"
            assert events[-1]["short"] == "Отвечу завтра."
            assert len(stream.calls) == 1
            ws.send_json({"type": "stop", "session_id": session_id})


def test_prompt_contains_explicit_no_fabrication_rule():
    # Задача 06.2: отдельный файл запрещает придумывать факты и учитывает ASR.
    path = Path(__file__).parents[1] / "session_server" / "prompts" / "answer_short.md"
    prompt = path.read_text(encoding="utf-8")
    assert "запрещено выдумывать факты" in prompt
    assert "поуэрпоинт" in prompt and "скуп" in prompt
    assert "1–3 предложения" in prompt and "первого лица" in prompt
