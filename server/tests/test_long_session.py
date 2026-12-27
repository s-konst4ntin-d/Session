"""Offline-проверки задачи 11, часть 1: длинные разговоры и фоновое резюме.

Сеть не используется: клиент модели — фейк, время — управляемые часы,
реплики подаются через тот же путь, что и результаты ASR (Session._execute_job).
"""

from __future__ import annotations

import asyncio
import gc
import json
import logging
import random
import time
import tracemalloc

import httpx
import pytest

from session_server.answer import AnswerManager
from session_server.asr import AsrService
from session_server.context import FinalUtterance, SessionContext, format_line
from session_server.llm import KimiClient
from session_server.protocol import RequestAnswer
from session_server.session import Session
from session_server.settings import Settings
from session_server.summary import SummaryManager
from session_server.vad import SpeechSegment
from tests.test_session_server import FakeAsrClient, FakeVad, settings

# Звонок «час и больше»: два часа, замер памяти — между 90-й и 120-й минутой.
SESSION_S = 7200
SUMMARY_SECRET = "СЕКРЕТНАЯ-ТЕМА-РЕЗЮМЕ"  # Маркер: не должен попадать в журнал.


class TextAsr(FakeAsrClient):
    """ASR, возвращающий заранее заданный текст следующей реплики."""

    def __init__(self) -> None:
        super().__init__()
        self.next_text = "реплика"

    async def transcribe(self, wav: bytes) -> str:
        return self.next_text


class FakeAnswerClient:
    """Клиент модели: ответы, резюме и запись переданного резюме (без текстов)."""

    def __init__(self) -> None:
        self.summarize_calls = 0
        self.summarize_error: BaseException | None = None
        self.summarize_gate: asyncio.Event | None = None
        self.summary_args: list[str] = []  # summary из stream/stream_auto/stream_details

    async def summarize(self, previous: str, evicted: str, max_chars: int) -> str:
        self.summarize_calls += 1
        if self.summarize_gate is not None:
            await self.summarize_gate.wait()
        if self.summarize_error is not None:
            raise self.summarize_error
        await asyncio.sleep(0)
        return (previous + " " + evicted[:100])[-max_chars:]

    async def stream(self, context, utterance, summary=""):
        self.summary_args.append(summary)
        yield "Ответ."

    async def stream_auto(self, context, utterance, summary=""):
        self.summary_args.append(summary)
        yield 'AUTO/1 {"needs_answer":true,"needs_search":false,"search_query":""}\n'
        yield "Ответ."

    async def stream_details(self, context, utterance, short, sources, summary=""):
        self.summary_args.append(summary)
        yield None


def make_long_session(client: FakeAnswerClient, **values):
    messages: list[dict] = []

    async def send(message: dict) -> None:
        # Транскрипты не копим: иначе список сообщений теста исказит замер памяти.
        if not message["type"].startswith("transcript"):
            messages.append(message)

    asr = TextAsr()
    service = AsrService(asr, health_interval_s=3600)
    service.status = "ready"
    session = Session(
        settings(**values), service, send, lambda: FakeVad(), client
    )
    session.state = "active"
    return session, messages, asr


async def feed(session: Session, asr: TextAsr, number: int, source: str, text: str, t_us: int):
    """Одна финальная реплика: тот же путь, что у речи, найденной VAD (сегмент → ASR → контекст)."""
    asr.next_text = text
    segment = SpeechSegment(b"\0\0" * 512, t_us, t_us + 3_000_000)
    await session.finalize_segment(session.channels[source], segment)
    await session.scheduler.wait_idle()


async def close_all(session: Session) -> None:
    await session.asr.close()
    await session.close()


@pytest.mark.asyncio
async def test_long_session_summary_window_prompt_and_memory():
    # Задача 11, часть 1 (п. 1–4), тест «60 минут и больше» (здесь 120 мин): реплики
    # каждые 5–10 с; вытесненное уходит в резюме, окно и резюме ограничены, подсказка
    # содержит резюме, память (tracemalloc) в конце сессии не растёт.
    client = FakeAnswerClient()
    session, _messages, asr = make_long_session(client)
    clock = [0.0]
    session.summary._clock = lambda: clock[0]
    rng = random.Random(11)
    longest_summary = 0
    tracemalloc.start()
    # Записи журнала (их копит и pytest) не должны искажать замер памяти.
    logging.disable(logging.INFO)
    memory_mid = memory_end = 0
    t = 0.0
    number = 0
    try:
        while t < SESSION_S:
            t += rng.uniform(5, 10)
            clock[0] = t
            number += 1
            source = "remote" if rng.random() < 0.6 else "mic"
            text = f"{SUMMARY_SECRET} реплика {number} " + "слово " * rng.randint(15, 30)
            await feed(session, asr, number, source, text, round(t * 1_000_000))
            await asyncio.sleep(0.001)  # дать фоновому резюме выполниться
            longest_summary = max(longest_summary, len(session.summary.text))
            assert session.context.size <= session.context.max_chars
            assert session.summary.queue_chars <= 20_000
            if memory_mid == 0 and t >= SESSION_S * 3 // 4:
                gc.collect()
                memory_mid = tracemalloc.get_traced_memory()[0]
        gc.collect()
        memory_end = tracemalloc.get_traced_memory()[0]
    finally:
        logging.disable(logging.NOTSET)
        tracemalloc.stop()
    assert number > 400
    # Резюме обновлялось много раз и никогда не превышало лимит.
    assert session.summary.updates_total >= 10
    assert session.summary.failures_total == 0
    assert longest_summary <= 1500
    assert session.summary.text
    # В окне остались только последние реплики; вытесненное не потеряно, а учтено.
    assert len(session.context) < number // 2
    # Подсказка ответа содержит резюме: клиент модели получил его текущее значение.
    session.state = "active"
    await session.answers.handle(
        RequestAnswer.model_validate(
            {"type": "request_answer", "session_id": session.session_id, "request_id": "r_1"}
        )
    )
    await session.answers.active.task
    assert client.summary_args[-1] == session.summary.text
    # Память не растёт: прирост за последнюю четверть сессии (учёт реплик уже на пределе)
    # (линейный рост по числу реплик дал бы сотни КБ).
    growth = memory_end - memory_mid
    assert growth < 50_000, f"рост памяти за последнюю четверть сессии: {growth} байт"
    await close_all(session)
    # Закрытие сессии удаляет резюме и очередь.
    assert session.summary.text == "" and session.summary.queue_chars == 0


@pytest.mark.asyncio
async def test_summary_failure_keeps_previous_and_evicted_wait_for_next_attempt(caplog):
    # Задача 11.2: ошибка резюме — не ошибка для пользователя; прошлое резюме остаётся,
    # вытесненное ждёт следующей попытки (после паузы между попытками).
    caplog.set_level(logging.INFO)
    clock = [0.0]
    calls: list[str] = []
    state = {"fail": False}

    class Client:
        async def summarize(self, previous, evicted, max_chars):
            calls.append(previous)
            if state["fail"]:
                raise RuntimeError("шлюз недоступен")
            return "Резюме " + str(len(calls))

    manager = SummaryManager(
        Client(), trigger_chars=100, interval_s=300, retry_backoff_s=30, clock=lambda: clock[0]
    )

    def evict(n: int) -> None:
        manager.add_evicted(FinalUtterance(f"u_{n}", "remote", "а" * 60, n, n + 1))

    evict(1)
    evict(2)
    manager.poke()
    await manager._task
    assert manager.text == "Резюме 1" and manager.queue_chars == 0
    # Сбой: текст прежний, очередь сохранена.
    state["fail"] = True
    evict(3)
    evict(4)
    manager.poke()
    await manager._task
    assert manager.text == "Резюме 1"
    assert manager.failures_total == 1 and manager.queue_chars == 2 * (len('Собеседник: ') + 60 + 1)
    assert "шлюз недоступен" not in caplog.text
    # В журнал — только длина и время обновления, без текста резюме.
    assert "Резюме обновлено: длина=8" in caplog.text
    assert "Резюме не обновлено, прошлое сохранено" in caplog.text
    # Сразу повторять нельзя (пауза), позже — можно, очередь уходит вместе с новой репликой.
    state["fail"] = False
    evict(5)
    manager.poke()
    assert not manager.running
    clock[0] += 31
    manager.poke()
    await manager._task
    assert manager.text == "Резюме 3" and manager.queue_chars == 0
    assert calls[-1] == "Резюме 1"  # новое резюме строится из прошлого


@pytest.mark.asyncio
async def test_summary_runs_on_interval_when_new_evicted_present():
    # Задача 11.2: ≥ 5 минут с прошлого обновления при наличии новых вытесненных реплик.
    clock = [1000.0]

    class Client:
        async def summarize(self, previous, evicted, max_chars):
            return "Резюме"

    manager = SummaryManager(Client(), trigger_chars=3000, interval_s=300, clock=lambda: clock[0])
    manager.poke()
    assert not manager.running  # вытесненных нет — вызова нет, сколько бы ни прошло
    clock[0] += 1000
    manager.poke()
    assert not manager.running
    manager.add_evicted(FinalUtterance("u_1", "remote", "короткая реплика", 0, 1))
    clock[0] += 299
    manager.poke()
    assert not manager.running  # 3000 символов не набралось, 5 минут не прошло
    clock[0] += 2
    manager.poke()
    assert manager.running
    await manager._task
    assert manager.text == "Резюме" and manager.updated_at == clock[0]


@pytest.mark.asyncio
async def test_summary_hung_does_not_block_answers_which_use_previous_summary():
    # Задача 11.2: вызов не блокирует ответы; пока резюме обновляется (здесь — зависло),
    # ответы используют прошлое резюме; одновременно идёт не более одного вызова.
    client = FakeAnswerClient()
    session, messages, asr = make_long_session(client, context_max_chars=1000)
    session.summary.trigger_chars = 100
    session.summary.text = "ПРОШЛОЕ РЕЗЮМЕ"
    client.summarize_gate = asyncio.Event()  # summarize() зависает
    for number in range(1, 9):
        await feed(session, asr, number, "remote", "слово " * 40, number * 1_000_000)
        await asyncio.sleep(0)
    assert session.summary.running and client.summarize_calls == 1
    # Ответ приходит во время зависшего резюме и содержит прежнее резюме.
    await session.answers.handle(
        RequestAnswer.model_validate(
            {"type": "request_answer", "session_id": session.session_id, "request_id": "r_1"}
        )
    )
    await asyncio.wait_for(session.answers.active.task, timeout=2)
    done = [m for m in messages if m["type"] == "answer_done"]
    assert done and done[0]["short"] == "Ответ."
    assert client.summary_args[-1] == "ПРОШЛОЕ РЕЗЮМЕ"
    assert client.summarize_calls == 1
    # Закрытие сессии отменяет зависший вызов.
    await close_all(session)
    assert session.summary.text == ""


@pytest.mark.asyncio
async def test_summary_queue_is_bounded_with_info_log(caplog):
    # Задача 11.2: очередь «на резюме» ограничена ~20 000 символов; при переполнении
    # теряются самые старые реплики, INFO-лог без текста.
    caplog.set_level(logging.INFO)

    class Client:
        async def summarize(self, previous, evicted, max_chars):
            raise RuntimeError("недоступно")

    manager = SummaryManager(Client(), trigger_chars=10**9, interval_s=10**9)
    for number in range(400):
        manager.add_evicted(FinalUtterance(f"u_{number}", "remote", f"{SUMMARY_SECRET} " + "я" * 79, number, number + 1))
    assert manager.queue_chars <= 20_000
    assert manager.dropped_chars_total > 0
    assert "Очередь резюме переполнена" in caplog.text
    assert SUMMARY_SECRET not in caplog.text
    # Сохранились самые новые реплики.
    assert manager._queue[-1][0] == 400


def test_context_hands_evicted_utterances_to_callback_and_keeps_time_order():
    # Задача 11.1: вытесняемые реплики не теряются; реплики лежат по времени начала
    # (после досылки звука каналы могут завершиться не по порядку).
    evicted: list[str] = []
    context = SessionContext(60, on_evict=lambda item: evicted.append(item.utterance_id))
    context.add(FinalUtterance("u_2", "remote", "вторая", 20, 30))
    context.add(FinalUtterance("u_1", "mic", "первая", 10, 15))  # пришла позже, раньше по времени
    assert [item.utterance_id for item in context.items] == ["u_1", "u_2"]
    context.add(FinalUtterance("u_3", "remote", "третья реплика подлиннее", 40, 50))
    context.add(FinalUtterance("u_4", "remote", "четвёртая реплика подлиннее", 60, 70))
    assert evicted and evicted[0] == "u_1"
    assert [item.utterance_id for item in context.items][-1] == "u_4"


@pytest.mark.asyncio
async def test_prompt_contains_summary_block_before_transcript_in_one_user_message():
    # Задача 11.3: блок «Кратко о ранее сказанном: …» перед расшифровкой во всех трёх
    # подсказках; формат одного user-сообщения (06b) сохраняется.
    client = KimiClient(
        Settings(_env_file=None, ai_fallback_model=""), http_client=httpx.AsyncClient()
    )
    context = (FinalUtterance("u_1", "remote", "Привет", 0, 1),)
    target = FinalUtterance("u_2", "remote", "Когда срок?", 2, 3)
    for build in (client.short_messages, client.auto_messages):
        messages = build(context, target, "Обсуждали сроки миграции.")
        assert [m["role"] for m in messages] == ["system", "user"]
        user = messages[1]["content"]
        assert user.startswith("Кратко о ранее сказанном: Обсуждали сроки миграции.\n\n")
        assert user.index("Кратко о ранее сказанном") < user.index("Расшифровка разговора")
        assert user.count("Кратко о ранее сказанном") == 1
    # Без резюме блока нет, формат прежний.
    plain = client.short_messages(context, target)[1]["content"]
    assert plain.startswith("Расшифровка разговора (по времени):")
    # Подробности: блок идёт первым в user-сообщении.
    captured: list[list[dict]] = []

    async def fake_stream(messages, **kwargs):
        captured.append(messages)
        yield 'DETAILS/1 {"corrected":false}\n'
        yield "Текст."

    client._stream_messages = fake_stream  # type: ignore[method-assign]
    chunks = [
        chunk
        async for chunk in client.stream_details(
            context, target, "Кратко.", [], summary="Обсуждали сроки."
        )
    ]
    assert chunks and captured
    assert captured[0][1]["content"].startswith("Кратко о ранее сказанном: Обсуждали сроки.\n\n")
    await client._http.aclose()


@pytest.mark.asyncio
async def test_answer_manager_passes_summary_only_when_present():
    # Задача 11.3: клиент без поддержки резюме вызывается как раньше, пока резюме нет;
    # автоответ тоже получает резюме.
    client = FakeAnswerClient()
    context = SessionContext()
    context.add(FinalUtterance("u_remote_1", "remote", "Когда будет готово?", 0, 20_000))
    sent: list[dict] = []

    async def send(message):
        sent.append(message)

    summary = {"text": ""}
    answers = AnswerManager(
        "s_A", context, client, send, auto_answer=True, summary=lambda: summary["text"]
    )
    request = RequestAnswer.model_validate(
        {"type": "request_answer", "session_id": "s_A", "request_id": "r_1"}
    )
    await answers.handle(request)
    await answers.active.task
    assert client.summary_args == [""]
    summary["text"] = "Резюме"
    context.add(FinalUtterance("u_remote_2", "remote", "Расскажите про сроки?", 10_000_000, 12_000_000))
    await answers.handle_auto_final("u_remote_2")
    await answers.active.task
    assert client.summary_args[-1] == "Резюме"


@pytest.mark.asyncio
async def test_kimi_summarize_uses_details_model_prompt_and_fallback_threshold():
    # Задача 11.2: та же модель, что для подробностей (AI_DETAILS_*), без рассуждений
    # (extra_body подробностей), отдельный файл подсказки; пустой ответ — ошибка.
    captured: list[dict] = []

    async def handler(request: httpx.Request) -> httpx.Response:
        captured.append(json.loads(request.content))
        body = (
            'data: {"choices":[{"delta":{"content":"Новое "}}]}\n\n'
            'data: {"choices":[{"delta":{"content":"резюме."}}]}\n\n'
            "data: [DONE]\n\n"
        )
        return httpx.Response(200, content=body.encode(), headers={"content-type": "text/event-stream"})

    http = httpx.AsyncClient(transport=httpx.MockTransport(handler))
    client = KimiClient(
        Settings(
            _env_file=None,
            ai_model="main-model",
            ai_details_model="details-model",
            ai_details_extra_body='{"chat_template_kwargs":{"enable_thinking":false}}',
            ai_fallback_model="",
        ),
        http_client=http,
    )
    result = await client.summarize("Старое резюме.", "Вы: привет", 1500)
    assert result == "Новое резюме."
    payload = captured[0]
    assert payload["model"] == "details-model"
    assert payload["chat_template_kwargs"] == {"enable_thinking": False}
    assert payload["messages"][0]["role"] == "system" and "резюме" in payload["messages"][0]["content"]
    user = payload["messages"][1]["content"]
    assert "Старое резюме." in user and "Вы: привет" in user and "1500" in user
    await http.aclose()


def test_gap_mark_is_rendered_as_is_in_transcript_lines():
    # Задача 11: отметка пропуска не подписывается «Собеседник:».
    gap = FinalUtterance("gap_1", "gap", "[пропуск 12 с]", 0, 12_000_000)
    assert format_line(gap) == "[пропуск 12 с]"
    assert format_line(FinalUtterance("u_1", "mic", "да", 0, 1)) == "Вы: да"
