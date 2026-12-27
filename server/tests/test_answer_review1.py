"""Регрессионные offline-тесты первого круга ревью задачи 06."""

from __future__ import annotations

import asyncio
import json
import logging

import httpx
import pytest
from pydantic import SecretStr

from session_server.answer import AnswerManager
from session_server.context import FinalUtterance, SessionContext
from session_server.llm import KimiClient, LlmError, LlmTimeout
from session_server.protocol import RequestAnswer

from tests.test_answer import FakeStream, manager, request, utterance


def review_settings(**kwargs) -> object:
    values = {
        "session_token": SecretStr("offline"),
        "ai_api_key": SecretStr("review-secret-key"),
        "ai_first_token_timeout_s": 0.05,
        "ai_read_timeout_s": 1.0,
    }
    values.update(kwargs)
    from session_server.settings import Settings

    return Settings(**values)


@pytest.mark.asyncio
async def test_first_token_timeout_does_not_cover_rest_or_slow_send():
    # Ревью 1: первый content вовремя, следующий позже TTFT timeout, но в read timeout.
    async def body():
        yield 'data: {"choices":[{"delta":{"content":"Первый "}}]}\n\n'.encode()
        await asyncio.sleep(0.08)
        yield 'data: {"choices":[{"delta":{"content":"второй."}}]}\n\n'.encode()
        yield b"data: [DONE]\n\n"

    class BodyStream(httpx.AsyncByteStream):
        async def __aiter__(self):
            async for chunk in body():
                yield chunk

    async def handler(http_request):
        return httpx.Response(200, stream=BodyStream(), request=http_request)

    http = httpx.AsyncClient(transport=httpx.MockTransport(handler))
    client = KimiClient(review_settings(), http_client=http)
    item = utterance()
    context = SessionContext()
    context.add(item)
    messages = []
    send_lock = asyncio.Lock()

    async def slow_send(message):
        async with send_lock:
            # send дольше first-token timeout не должен молча отменить генерацию.
            await asyncio.sleep(0.07)
            messages.append(message)

    answers = AnswerManager("s_A", context, client, slow_send)
    await answers.handle(request())
    await asyncio.wait_for(answers.active.task, timeout=1.0)
    assert messages[-1]["type"] == "answer_done"
    assert messages[-1]["short"] == "Первый второй."
    await answers.close()
    await http.aclose()


@pytest.mark.asyncio
async def test_cancel_during_slow_send_has_single_terminal_and_no_replay_mismatch():
    # Ревью 2: cancelled не перезаписывается done/error даже при медленном send.
    gate = asyncio.Event()
    stream = FakeStream([["Текст.", gate, "Поздний текст."]])
    context = SessionContext()
    context.add(utterance())
    context.add(FinalUtterance("u_remote_2", "remote", "Новый вопрос?", 20_000, 40_000))
    messages = []

    async def slow_send(message):
        await asyncio.sleep(0.02)
        messages.append(message)

    answers = AnswerManager("s_A", context, stream, slow_send)
    await answers.handle(request("r_old", "u_remote_1"))
    await asyncio.sleep(0.03)

    async def new_stream(context, item):
        yield "Новый ответ."

    stream.stream = new_stream
    await answers.handle(request("r_new", "u_remote_2"))
    await answers.active.task
    old = answers.requests["r_old"]
    old_terminals = [m for m in messages if m.get("request_id") == "r_old" and m["type"] in {
        "answer_done", "answer_cancelled", "error"
    }]
    assert len(old_terminals) == 1 and old_terminals[0]["type"] == "answer_cancelled"
    assert old.terminal["type"] == "answer_cancelled"
    assert not [m for m in messages if m.get("request_id") == "r_old" and m["type"] == "answer_delta" and m["delta"] == "Поздний текст."]
    await answers.close()


@pytest.mark.asyncio
async def test_done_send_pending_new_request_cannot_emit_cancelled_for_same_id():
    # Ревью 2: old task уже зарезервировал done внутри send_lock; cancelled запрещён.
    stream = FakeStream([["Старый ответ."], ["Новый ответ."]])
    context = SessionContext()
    context.add(utterance())
    context.add(FinalUtterance("u_remote_2", "remote", "Новый вопрос?", 20_000, 40_000))
    messages = []
    send_lock = asyncio.Lock()
    done_send_started = asyncio.Event()

    async def send(message):
        async with send_lock:
            if message["type"] == "answer_done" and message["request_id"] == "r_old":
                done_send_started.set()
                await asyncio.sleep(0.05)
            messages.append(message)

    answers = AnswerManager("s_A", context, stream, send)
    await answers.handle(request("r_old", "u_remote_1"))
    old_task = answers.active.task
    await asyncio.wait_for(done_send_started.wait(), timeout=0.5)
    old_entry = answers.requests["r_old"]
    assert old_entry.terminal["type"] == "answer_done"
    assert not old_entry.terminal_sent
    # Replay во время pending ничего не отправляет и считается выполняющимся.
    before_replay = len(messages)
    await answers.handle(request("r_old", "u_remote_1"))
    assert len(messages) == before_replay
    await answers.handle(request("r_new", "u_remote_2"))
    await asyncio.gather(old_task, answers.active.task)
    old_events = [m for m in messages if m.get("request_id") == "r_old"]
    assert not [m for m in old_events if m["type"] == "answer_cancelled"]
    assert [m["type"] for m in old_events].count("answer_done") == 1
    assert old_entry.terminal["type"] == "answer_done" and old_entry.terminal_sent
    await answers.close()


@pytest.mark.asyncio
async def test_cancelled_running_replay_does_not_emit_unseen_terminal():
    # Ревью 2: replay pending cancelled не отправляет несуществовавший терминал.
    stream = FakeStream([[asyncio.Event()]])
    send_lock = asyncio.Lock()
    messages = []

    async def slow_send(message):
        async with send_lock:
            await asyncio.sleep(0.02)
            messages.append(message)

    context = SessionContext()
    context.add(utterance())
    answers = AnswerManager("s_A", context, stream, slow_send)
    await answers.handle(request())
    await send_lock.acquire()
    cancel_task = asyncio.create_task(answers.cancel_active(reason="stop", emit=True))
    await asyncio.sleep(0)
    entry = answers.active
    assert entry is not None and entry.terminal is not None
    assert not entry.terminal_sent
    terminal_before = list(messages)
    await answers.handle(request())
    assert messages == terminal_before
    send_lock.release()
    await cancel_task
    await answers.close()


@pytest.mark.asyncio
@pytest.mark.parametrize("terminal_type", ["answer_done", "answer_cancelled", "error"])
async def test_replay_pending_and_sent_for_each_terminal(terminal_type):
    # Ревью 2: pending молчит; sent replay повторяет ровно один исходный terminal.
    if terminal_type == "error":
        stream = FakeStream(error=LlmError())
    elif terminal_type == "answer_done":
        stream = FakeStream([["Ответ."]])
    else:
        stream = FakeStream([[asyncio.Event()]])
    messages = []
    lock = asyncio.Lock()
    sending = asyncio.Event()

    async def send(message):
        async with lock:
            if message["type"] == terminal_type:
                sending.set()
                await asyncio.sleep(0.02)
            messages.append(message)

    context = SessionContext()
    context.add(utterance())
    answers = AnswerManager("s_A", context, stream, send)
    await answers.handle(request())
    entry = answers.active
    task = entry.task
    if terminal_type == "answer_cancelled":
        cancel_task = asyncio.create_task(answers.cancel_active(reason="stop", emit=True))
        await sending.wait()
        active_task = cancel_task
    else:
        await asyncio.wait_for(sending.wait(), timeout=0.5)
        active_task = task
    assert entry.terminal["type"] == terminal_type and not entry.terminal_sent
    before = len(messages)
    await answers.handle(request())
    assert len(messages) == before
    await active_task
    assert entry.terminal_sent
    before = len(messages)
    await answers.handle(request())
    assert len(messages) == before + 1
    assert messages[-1]["type"] == terminal_type
    await answers.close()


@pytest.mark.asyncio
async def test_cancelled_send_does_not_leave_contradictory_terminal():
    # Ревью 2: отмена send(done) не даёт ложный done и последующий cancelled.
    stream = FakeStream([["Ответ."]])
    context = SessionContext()
    context.add(utterance())
    context.add(FinalUtterance("u_remote_2", "remote", "Новый вопрос?", 20_000, 40_000))
    messages = []
    done_started = asyncio.Event()

    async def send(message):
        if message["type"] == "answer_done" and message["request_id"] == "r_old":
            done_started.set()
            await asyncio.Event().wait()
        messages.append(message)

    answers = AnswerManager("s_A", context, stream, send)
    await answers.handle(request("r_old", "u_remote_1"))
    old_task = answers.active.task
    await asyncio.wait_for(done_started.wait(), timeout=0.5)
    old_task.cancel()
    await asyncio.gather(old_task, return_exceptions=True)
    entry = answers.requests["r_old"]
    assert entry.terminal is None and not entry.terminal_sent
    assert not [m for m in messages if m.get("request_id") == "r_old" and m["type"] == "answer_done"]
    assert not [m for m in messages if m.get("request_id") == "r_old" and m["type"] == "error"]
    # Последующая отмена не создаёт противоречивый terminal после неудачного send.
    await answers.cancel_active(reason="stop", emit=True)
    assert entry.terminal is None
    await answers.close()


@pytest.mark.asyncio
async def test_generator_is_closed_on_cancel_and_whitespace_precedes_retry():
    # Ревью 1/whitespace: aclosing вызывается детерминированно; whitespace не delta.
    closed = asyncio.Event()
    stream = FakeStream()

    async def waiting(context, item):
        try:
            yield "  \n"
            await asyncio.Event().wait()
        finally:
            closed.set()

    stream.stream = waiting
    answers, messages = manager(stream)
    await answers.handle(request())
    await asyncio.sleep(0)
    await answers.cancel_active(reason="stop", emit=True)
    assert closed.is_set()
    assert not [m for m in messages if m["type"] == "answer_delta"]
    await answers.close()


@pytest.mark.asyncio
async def test_whitespace_only_first_attempt_retried_once_without_delta():
    # Начальные whitespace не считаются ответом; retry сохраняет seq от 0.
    stream = FakeStream([[" \n", "\t"], ["Ответ."]])
    answers, messages = manager(stream)
    await answers.handle(request())
    await answers.active.task
    assert stream.started == 2
    deltas = [m for m in messages if m["type"] == "answer_delta"]
    assert len(deltas) == 1 and deltas[0]["seq"] == 0 and deltas[0]["delta"] == "Ответ."
    assert messages[-1]["short"] == "Ответ."


@pytest.mark.asyncio
@pytest.mark.parametrize("status", [401, 500])
async def test_real_client_error_logs_exclude_secret_prompt_context_and_body(status, caplog):
    # Ревью 4: настоящий KimiClient + MockTransport, DEBUG httpx/httpcore.
    secret = "review-secret-key"
    leaked = "секрет-в-ответе-сервера"
    caplog.set_level(logging.DEBUG)
    caplog.set_level(logging.DEBUG, logger="httpx")
    caplog.set_level(logging.DEBUG, logger="httpcore")

    def handler(http_request):
        return httpx.Response(status, text=leaked, request=http_request)

    http = httpx.AsyncClient(transport=httpx.MockTransport(handler))
    client = KimiClient(review_settings(), http_client=http)
    item = utterance(text="секретный-контекст-вопрос")
    with pytest.raises(LlmError):
        _ = [piece async for piece in client.stream((item,), item)]
    log = caplog.text
    assert secret not in log and leaked not in log
    assert "секретный-контекст-вопрос" not in log
    assert "поуэрпоинт" not in log and "запрещено выдумывать факты" not in log
    await http.aclose()


@pytest.mark.asyncio
async def test_real_client_httpx_timeout_has_safe_logs_and_type(caplog):
    # Ревью 4: httpx timeout преобразуется в llm_timeout, без секретов при DEBUG.
    secret = "review-secret-key"
    caplog.set_level(logging.DEBUG)
    caplog.set_level(logging.DEBUG, logger="httpx")
    caplog.set_level(logging.DEBUG, logger="httpcore")

    def handler(http_request):
        raise httpx.ReadTimeout("тайм-аут с секретным ключом не включаем", request=http_request)

    http = httpx.AsyncClient(transport=httpx.MockTransport(handler))
    client = KimiClient(review_settings(), http_client=http)
    item = utterance(text="контекст-не-журналировать")
    with pytest.raises(LlmTimeout) as timeout:
        _ = [piece async for piece in client.stream((item,), item)]
    assert timeout.value.code == "llm_timeout"
    log = caplog.text
    assert secret not in log and "контекст-не-журналировать" not in log
    assert "поуэрпоинт" not in log and "запрещено выдумывать факты" not in log
    await http.aclose()
