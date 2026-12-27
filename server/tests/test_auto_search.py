"""Offline-проверки задачи 09: AUTO/1, поиск, подробности и отмена."""

from __future__ import annotations

import asyncio
import time

import httpx
import pytest
from pydantic import SecretStr

from session_server.answer import AnswerManager
from session_server.auto_header import AutoFormatInvalid, AutoHeaderParser, parse_header_line
from session_server.context import FinalUtterance, SessionContext
from session_server.llm import DetailsChunk, LlmError
from session_server.protocol import RequestAnswer, RetrySearch, SetOutputs
from session_server.search import SearchClient, SearchOutcome, SearchUnavailable
from session_server.session import Session
from session_server.settings import Settings
from session_server.asr import AsrService
from session_server.scheduler import FINAL_REMOTE, AsrJob
from tests.test_session_server import FakeAsrClient, FakeVad


def header(answer=True, search=False, query=""):
    return (
        f'AUTO/1 {{"needs_answer":{str(answer).lower()},'
        f'"needs_search":{str(search).lower()},"search_query":"{query}"}}\n'
    )


class FakeAutoLlm:
    def __init__(self, auto_streams=(), details_streams=()) -> None:
        self.auto_streams = list(auto_streams)
        self.details_streams = list(details_streams)
        self.auto_calls = []
        self.details_calls = []

    async def stream(self, context, utterance):
        yield "Hotkey."

    async def stream_auto(self, context, utterance):
        index = min(len(self.auto_calls), max(0, len(self.auto_streams) - 1))
        self.auto_calls.append((context, utterance))
        pieces = self.auto_streams[index] if self.auto_streams else []
        for piece in pieces:
            if isinstance(piece, BaseException):
                raise piece
            if isinstance(piece, asyncio.Event):
                await piece.wait()
            else:
                yield piece

    async def stream_details(self, context, utterance, short, sources):
        index = min(len(self.details_calls), max(0, len(self.details_streams) - 1))
        self.details_calls.append((context, utterance, short, sources))
        pieces = self.details_streams[index] if self.details_streams else []
        for piece in pieces:
            if isinstance(piece, asyncio.Event):
                await piece.wait()
            else:
                yield piece


class FakeSearch:
    def __init__(self, outcomes=(), delay=0.0) -> None:
        self.outcomes = list(outcomes)
        self.delay = delay
        self.calls = []
        self.cancelled = 0

    async def search(self, query):
        self.calls.append(query)
        try:
            if self.delay:
                await asyncio.sleep(self.delay)
            index = min(len(self.calls) - 1, max(0, len(self.outcomes) - 1))
            outcome = self.outcomes[index] if self.outcomes else SearchOutcome()
            if isinstance(outcome, BaseException):
                raise outcome
            return outcome
        except asyncio.CancelledError:
            self.cancelled += 1
            raise


def item(identifier="u_remote_1", text="Что такое индекс?", at=0.0, source="remote"):
    """Реплика длиной 1 с, начавшаяся на `at` секунде времени захвата."""
    start = round(at * 1_000_000)
    return FinalUtterance(identifier, source, text, start, start + 1_000_000)


def make_manager(llm, search=None, *, details=True, auto=True, slow_send=False):
    context = SessionContext()
    context.add(item())
    messages = []

    async def send(message):
        if slow_send:
            await asyncio.sleep(0.005)
        messages.append(message)

    manager = AnswerManager(
        "s_A", context, llm, send,
        search_client=search,
        details_output=details,
        auto_answer=auto,
    )
    return manager, messages


async def start_auto(manager):
    await manager.handle_auto_final("u_remote_1")
    assert manager.active is not None
    return manager.active.task


async def finish(manager):
    task = manager.active.task if manager.active is not None else None
    if task is not None:
        await asyncio.wait_for(task, timeout=1)
    await manager.wait_idle()


def test_auto_header_grammar_stream_crlf_and_exact_refusal():
    # Протокол §7.1/.3: порядок полей, поток, единственный CRLF и точный отказ.
    parser = AutoHeaderParser()
    parsed = None
    body = ""
    for piece in ["AUTO", "/1 ", '{"needs_answer":true,', '"needs_search":false,', '"search_query":""}\r\n', " Ответ."]:
        new_header, delta = parser.feed(piece)
        parsed = new_header or parsed
        body += delta
    assert parsed.needs_answer and not parsed.needs_search
    assert body == "Ответ."
    refusal = AutoHeaderParser()
    refusal.feed('AUTO/1 {"needs_answer":false,"needs_search":false,"search_query":""}')
    assert not refusal.finish().needs_answer
    for invalid in (
        'AUTO/1 {"needs_search":false,"needs_answer":true,"search_query":""}',
        'AUTO/1 { "needs_answer":true,"needs_search":false,"search_query":""}',
        'AUTO/1 {"needs_answer":false,"needs_search":true,"search_query":"x"}',
        'AUTO/1\n{"needs_answer":true,"needs_search":false,"search_query":""}',
    ):
        with pytest.raises(AutoFormatInvalid):
            parse_header_line(invalid)


@pytest.mark.asyncio
async def test_valid_auto_streams_body_without_header_and_starts_search_immediately():
    # Задача 09.1/.2: один вызов, служебный текст не отправляется, поиск параллелен.
    llm = FakeAutoLlm([[header(search=True, query="индекс PostgreSQL"), "Короткий ответ."]])
    search = FakeSearch([SearchOutcome()], delay=0.02)
    manager, messages = make_manager(llm, search)
    task = await start_auto(manager)
    await finish(manager)
    deltas = [m for m in messages if m["type"] == "answer_delta" and m["part"] == "short"]
    assert "".join(m["delta"] for m in deltas) == "Короткий ответ."
    assert all("AUTO/1" not in m.get("delta", "") for m in messages)
    started = next(m for m in messages if m["type"] == "search_status" and m["status"] == "started")
    assert started["query"] == "индекс PostgreSQL"
    assert len(llm.auto_calls) == 1
    await manager.close()


@pytest.mark.asyncio
async def test_needs_answer_false_cancels_call_without_body_or_search():
    # Задача 09.1: needs_answer=false → not_needed, поиска и видимого текста нет.
    gate = asyncio.Event()
    llm = FakeAutoLlm([[header(answer=False), gate]])
    search = FakeSearch()
    manager, messages = make_manager(llm, search)
    await start_auto(manager)
    await finish(manager)
    assert messages[-1]["type"] == "answer_cancelled"
    assert messages[-1]["reason"] == "not_needed"
    assert not search.calls
    assert not [m for m in messages if m["type"] == "answer_delta"]
    await manager.close()


@pytest.mark.asyncio
@pytest.mark.parametrize("broken", ["Вы: ответ", 'AUTO/1 {"needs_answer":'])
async def test_garbage_or_truncated_header_retries_once_then_conservative_refusal(broken):
    # Задача 09.1/.8: мусор и обрыв не показываются; один повтор и метрика.
    llm = FakeAutoLlm([[broken], [broken]])
    search = FakeSearch()
    manager, messages = make_manager(llm, search)
    await start_auto(manager)
    await finish(manager)
    assert len(llm.auto_calls) == 2
    assert messages[-1]["reason"] == "not_needed"
    assert manager.auto_answer_format_failures_total == 1
    assert not search.calls
    assert not [m for m in messages if m["type"] == "answer_delta"]
    await manager.close()


@pytest.mark.asyncio
async def test_next_final_same_group_supersedes_and_uses_extended_group():
    # Задача 09 опыт 06b: следующий финал вытесняет ответ на обрывок вопроса.
    gate = asyncio.Event()
    llm = FakeAutoLlm([
        [header(), "Обрывок.", gate],
        [header(), "Полный ответ."],
    ])
    manager, messages = make_manager(llm, None)
    first_task = await start_auto(manager)
    while len(llm.auto_calls) < 1:
        await asyncio.sleep(0)
    manager.context.add(item("u_remote_2", "и как он ускоряет запрос?"))
    await manager.handle_auto_final("u_remote_2")
    second_task = manager.active.task
    await asyncio.gather(first_task, second_task, return_exceptions=True)
    assert first_task.cancelled()
    cancelled = next(m for m in messages if m["type"] == "answer_cancelled")
    assert cancelled["reason"] == "superseded"
    assert llm.auto_calls[-1][1].text == "Что такое индекс? и как он ускоряет запрос?"
    assert messages[-1]["short"] == "Полный ответ."
    await manager.close()


@pytest.mark.asyncio
async def test_short_delta_does_not_wait_for_slow_search():
    # Задача 09.2/.8: на фейковой задержке 0,2 с short приходит раньше поиска.
    llm = FakeAutoLlm([[header(search=True, query="query"), "Ответ."]])
    search = FakeSearch([SearchOutcome()], delay=0.2)
    manager, messages = make_manager(llm, search)
    await start_auto(manager)
    deadline = time.monotonic() + 0.12
    while not any(m["type"] == "answer_delta" for m in messages):
        assert time.monotonic() < deadline
        await asyncio.sleep(0.005)
    assert not any(m["type"] == "search_status" and m["status"] == "empty" for m in messages)
    await finish(manager)
    await manager.close()


@pytest.mark.asyncio
async def test_sources_details_corrected_and_retry_after_failure():
    # Задача 09.4/.5: sources, потоковые details/corrected, failed и retry того же ID.
    outcome = SearchOutcome(items=[])
    from session_server.protocol import SourceItem
    outcome.items = [SourceItem(title="Документ", url="https://example.com/doc", snippet="Сниппет")]
    outcome.pages["https://example.com/doc"] = "Текст страницы"
    search = FakeSearch([SearchUnavailable(), outcome])
    llm = FakeAutoLlm(
        [[header(search=True, query="индекс"), "Краткий."]],
        details_streams=[[DetailsChunk(True, "Подробности [1].")]],
    )
    manager, messages = make_manager(llm, search)
    await start_auto(manager)
    await finish(manager)
    request_id = llm.auto_calls[0][1].utterance_id.replace("u_remote", "r_auto")
    done = next(m for m in messages if m["type"] == "answer_done")
    assert done["without_sources"] is True
    await manager.retry_search(RetrySearch(session_id="s_A", request_id=done["request_id"]))
    await manager.wait_idle()
    source = next(m for m in messages if m["type"] == "sources")
    assert source["items"][0]["url"] == "https://example.com/doc"
    details = [m for m in messages if m["type"] == "answer_delta" and m["part"] == "details"]
    assert "".join(m["delta"] for m in details) == "Подробности [1]."
    assert messages[-1]["type"] == "answer_done" and messages[-1]["corrected"] is True
    assert len(llm.auto_calls) == 1
    assert len(llm.details_calls) == 1
    await manager.close()


@pytest.mark.asyncio
async def test_empty_search_has_empty_status_and_empty_sources_without_failure_flag():
    # Задача 09.5: пустая выдача — empty, но не without_sources.
    search = FakeSearch([SearchOutcome()])
    # Задача 15: подробности должны получиться, иначе их сбой (пустой ответ
    # модели) честно помечается without_sources, а тест проверяет пустой поиск.
    llm = FakeAutoLlm(
        [[header(search=True, query="ничего"), "Ответ."]],
        details_streams=[[DetailsChunk(False), DetailsChunk(None, "Подробности.")]],
    )
    manager, messages = make_manager(llm, search)
    await start_auto(manager)
    await finish(manager)
    assert any(m["type"] == "search_status" and m["status"] == "empty" for m in messages)
    assert any(m["type"] == "sources" and m["items"] == [] for m in messages)
    assert messages[-1]["type"] == "answer_done"
    assert messages[-1]["without_sources"] is False
    await manager.close()


@pytest.mark.asyncio
async def test_outputs_disable_details_search_and_auto_without_generating_disabled_parts():
    # Задача 09.6: details=false не вызывает поиск; auto=false не вызывает LLM.
    llm = FakeAutoLlm([[header(search=True, query="query"), "Ответ."]])
    search = FakeSearch()
    manager, messages = make_manager(llm, search, details=False, auto=True)
    await start_auto(manager)
    await finish(manager)
    assert search.calls == [] and llm.details_calls == []
    disabled, _ = make_manager(llm, search, auto=False)
    await disabled.handle_auto_final("u_remote_1")
    assert disabled.active is None
    await manager.close()
    await disabled.close()


@pytest.mark.asyncio
async def test_disabling_auto_cancels_running_auto_and_hotkey_supersedes_it():
    # Задача 09.6/.7: выключение auto и hotkey отменяют генерацию и её поиск.
    gate = asyncio.Event()
    llm = FakeAutoLlm([[header(search=True, query="query"), gate], [header(), "Новый."]])
    search = FakeSearch([SearchOutcome()], delay=10)
    manager, messages = make_manager(llm, search)
    task = await start_auto(manager)
    while not search.calls:
        await asyncio.sleep(0)
    await manager.set_outputs(SetOutputs(session_id="s_A", details=True, auto_answer=False))
    await asyncio.gather(task, return_exceptions=True)
    assert search.cancelled == 1
    assert any(m["type"] == "search_status" and m["status"] == "cancelled" for m in messages)

    llm2 = FakeAutoLlm([[header(), gate]])
    manager2, messages2 = make_manager(llm2, None)
    task2 = await start_auto(manager2)
    while not llm2.auto_calls:
        await asyncio.sleep(0)
    await manager2.handle(RequestAnswer(session_id="s_A", request_id="r_hotkey"))
    await asyncio.gather(task2, return_exceptions=True)
    assert task2.cancelled()
    assert manager2.active.trigger == "hotkey"
    await manager.close()
    await manager2.close()


@pytest.mark.asyncio
async def test_slow_transcript_send_does_not_change_auto_group_or_supersede_order():
    # Задача 09 опыт 06b: медленный send не влияет на сборку новой auto-группы.
    gate = asyncio.Event()
    llm = FakeAutoLlm([[header(), gate], [header(), "Полный."]])
    manager, messages = make_manager(llm, None, slow_send=True)
    first = await start_auto(manager)
    while not llm.auto_calls:
        await asyncio.sleep(0)
    manager.context.add(item("u_remote_2", "вторая часть"))
    await manager.handle_auto_final("u_remote_2")
    second = manager.active.task
    await asyncio.gather(first, second, return_exceptions=True)
    assert llm.auto_calls[-1][1].text == "Что такое индекс? вторая часть"
    types = [m["type"] for m in messages]
    assert types.index("answer_cancelled") < types.index("answer_started", 1)
    await manager.close()


@pytest.mark.asyncio
async def test_waiting_hotkey_is_not_superseded_by_auto_final():
    # Ревью 09 круг 1: hotkey с utterance=None ждёт финал и приоритетнее auto.
    waiting = asyncio.Event()

    async def wait_remote_final():
        await waiting.wait()

    llm = FakeAutoLlm([[header(), "Автоответ не нужен."]])
    context = SessionContext()
    context.add(item())
    messages = []

    async def send(message):
        messages.append(message)

    manager = AnswerManager(
        "s_A", context, llm, send,
        remote_needs_wait=lambda: not waiting.is_set(),
        wait_remote_final=wait_remote_final,
        search_client=FakeSearch(),
        details_output=True,
        auto_answer=True,
    )
    await manager.handle(RequestAnswer(session_id="s_A", request_id="r_hotkey"))
    hotkey = manager.active
    assert hotkey.utterance is None
    while not any(m["type"] == "answer_started" for m in messages):
        await asyncio.sleep(0)
    manager.context.add(item("u_remote_2", "продолжение вопроса"))
    await manager.handle_auto_final("u_remote_2")
    assert manager.active is hotkey
    assert not llm.auto_calls
    assert not any(m["type"] == "answer_cancelled" for m in messages)
    waiting.set()
    await asyncio.wait_for(hotkey.task, timeout=1)
    assert messages[-1]["type"] == "answer_done"
    await manager.close()


@pytest.mark.asyncio
async def test_auto_during_details_emits_cancelled_before_superseded_not_done():
    # Ревью 09 круг 1: активный search/details отменяется только cancel_active.
    gate = asyncio.Event()
    outcome = SearchOutcome()
    from session_server.protocol import SourceItem
    outcome.items = [SourceItem(title="Документ", url="https://example.com", snippet="")]
    llm = FakeAutoLlm(
        [
            [header(search=True, query="первый"), "Первый ответ."],
            [header(), "Второй ответ."],
        ],
        details_streams=[[gate, "Поздние подробности."]],
    )
    search = FakeSearch([outcome])
    manager, messages = make_manager(llm, search)
    await start_auto(manager)
    first_entry = manager.active
    first_id = first_entry.request.request_id
    while not llm.details_calls:
        await asyncio.sleep(0)
    manager.context.add(item("u_remote_2", "Новый вопрос?"))
    await manager.handle_auto_final("u_remote_2")
    await finish(manager)
    old = [m for m in messages if m.get("request_id") == first_id]
    types = [m["type"] for m in old]
    assert "answer_done" not in types
    assert types.index("search_status") < types.index("answer_cancelled")
    assert next(m for m in old if m["type"] == "search_status")["status"] == "started"
    assert [m["status"] for m in old if m["type"] == "search_status"][-1] == "cancelled"
    assert old[-1]["type"] == "answer_cancelled" and old[-1]["reason"] == "superseded"
    assert first_entry.search_task.cancelled()
    assert messages[-1]["type"] == "answer_done"
    assert messages[-1]["short"] == "Второй ответ."
    await manager.close()


@pytest.mark.asyncio
async def test_new_question_during_partial_details_retry_restores_previous_done():
    # Ревью 09 круг 2: отмена retry не выпускает done с обрезанными details.
    gate = asyncio.Event()
    search = FakeSearch([SearchUnavailable(), SearchOutcome()])
    llm = FakeAutoLlm(
        [
            [header(search=True, query="первый"), "Первый краткий."],
            [header(), "Новый краткий."],
        ],
        details_streams=[[DetailsChunk(False, "Обрывок новых details."), gate]],
    )
    manager, messages = make_manager(llm, search)
    await start_auto(manager)
    await finish(manager)
    request_id = manager.requests[next(iter(manager.requests))].request.request_id
    previous_done = manager.requests[request_id].terminal.copy()
    assert previous_done["short"] == "Первый краткий."
    assert previous_done["without_sources"] is True
    assert "details" not in previous_done
    await manager.retry_search(RetrySearch(session_id="s_A", request_id=request_id))
    while not any(
        m["type"] == "answer_delta" and m["part"] == "details"
        for m in messages
    ):
        await asyncio.sleep(0)
    manager.context.add(item("u_remote_2", "Новый вопрос?"))
    await manager.handle_auto_final("u_remote_2")
    await finish(manager)
    old = [m for m in messages if m.get("request_id") == request_id]
    restored = old[-1]
    assert restored["type"] == "answer_done"
    assert restored == previous_done
    assert [m["status"] for m in old if m["type"] == "search_status"][-2:] == [
        "empty", "cancelled"
    ]
    assert sum(m["type"] == "answer_done" for m in old) == 2
    assert all(m.get("details") != "Обрывок новых details." for m in old)
    entry = manager.requests[request_id]
    assert entry.terminal == previous_done and entry.terminal_sent
    assert entry.retrying is False
    await manager.handle(RequestAnswer(
        session_id="s_A", request_id=request_id, utterance_id="u_remote_1"
    ))
    assert messages[-1] == previous_done
    assert messages[-2]["type"] == "answer_done"
    assert messages[-2]["short"] == "Новый краткий."
    await manager.close()


@pytest.mark.asyncio
@pytest.mark.parametrize("terminal", ["answer_cancelled", "error"])
async def test_retry_search_after_cancel_or_error_is_invalid_and_does_not_restart(terminal):
    # Ревью 09 круг 1: retry только после отправленного answer_done с short.
    gate = asyncio.Event()
    search = FakeSearch([SearchOutcome()], delay=10)
    if terminal == "error":
        llm = FakeAutoLlm([[header(search=True, query="query"), LlmError()]])
    else:
        llm = FakeAutoLlm([[header(search=True, query="query"), gate]])
    manager, messages = make_manager(llm, search)
    task = await start_auto(manager)
    request_id = manager.active.request.request_id
    if terminal == "error":
        await asyncio.wait_for(task, timeout=1)
    else:
        while not search.calls:
            await asyncio.sleep(0)
        await manager.cancel_active(reason="stop", emit=True)
    before = len(search.calls)
    await manager.retry_search(RetrySearch(session_id="s_A", request_id=request_id))
    assert messages[-1]["type"] == "error" and messages[-1]["code"] == "invalid_state"
    assert len(search.calls) == before
    assert len(llm.details_calls) == 0
    entry = manager.requests[request_id]
    assert entry.terminal["type"] == terminal
    assert entry.retrying is False
    await manager.close()


@pytest.mark.asyncio
async def test_retry_search_during_generation_and_with_details_disabled_is_invalid():
    # Ревью 09 круг 1: отсутствие done и details=false не создают фоновый поиск.
    gate = asyncio.Event()
    llm = FakeAutoLlm([[header(search=True, query="query"), gate, "Ответ."]])
    search = FakeSearch([SearchOutcome()], delay=10)
    manager, messages = make_manager(llm, search)
    await start_auto(manager)
    request_id = manager.active.request.request_id
    while not search.calls:
        await asyncio.sleep(0)
    await manager.retry_search(RetrySearch(session_id="s_A", request_id=request_id))
    assert messages[-1]["code"] == "invalid_state"
    await manager.cancel_active(reason="stop", emit=True)

    llm2 = FakeAutoLlm([[header(search=True, query="query"), "Ответ."]])
    manager2, messages2 = make_manager(llm2, FakeSearch(), details=False)
    await start_auto(manager2)
    await finish(manager2)
    request_id2 = manager2.requests[next(iter(manager2.requests))].request.request_id
    await manager2.retry_search(RetrySearch(session_id="s_A", request_id=request_id2))
    assert messages2[-1]["code"] == "invalid_state"
    assert not manager2.requests[request_id2].retrying
    await manager.close()
    await manager2.close()


@pytest.mark.asyncio
async def test_empty_body_retry_cancels_previous_search_before_second_auto_call():
    # Ревью 09 круг 1: повтор пустого AUTO/1 не создаёт параллельный search/details.
    first_stream_finished = asyncio.Event()
    llm = FakeAutoLlm([
        [header(search=True, query="первый"), first_stream_finished],
        [header(), "Ответ после повтора."],
    ])
    search = FakeSearch([SearchOutcome()], delay=10)
    manager, messages = make_manager(llm, search)
    await start_auto(manager)
    while not search.calls:
        await asyncio.sleep(0)
    first_stream_finished.set()
    await finish(manager)
    assert len(llm.auto_calls) == 2
    assert len(search.calls) == 1
    assert search.cancelled == 1
    assert not llm.details_calls
    statuses = [m["status"] for m in messages if m["type"] == "search_status"]
    assert statuses == ["started", "cancelled"]
    assert messages[-1]["type"] == "answer_done"
    assert messages[-1]["short"] == "Ответ после повтора."
    await manager.close()


@pytest.mark.asyncio
async def test_early_empty_body_retry_does_not_emit_cancelled_before_started():
    # Ревью 09 круг 2: отмена задачи до её первого шага не создаёт cancelled.
    context = SessionContext()
    context.add(item())
    messages = []
    started_send = asyncio.Event()
    release_started = asyncio.Event()

    async def send(message):
        if message["type"] == "answer_started":
            started_send.set()
            await release_started.wait()
        messages.append(message)

    llm = FakeAutoLlm([
        [header(search=True, query="первый")],
        [header(), "Ответ после повтора."],
    ])
    manager = AnswerManager(
        "s_A", context, llm, send,
        search_client=FakeSearch(), details_output=True, auto_answer=True,
    )
    await start_auto(manager)
    await asyncio.wait_for(started_send.wait(), timeout=1)
    release_started.set()
    await finish(manager)
    assert len(llm.auto_calls) == 2
    assert not any(m["type"] == "search_status" for m in messages)
    assert messages[-1]["type"] == "answer_done"
    await manager.close()


@pytest.mark.asyncio
async def test_llm_error_cancels_started_search_without_answer_done():
    # Ревью 09 рекомендация: ошибка AUTO/1 не оставляет поиск выполняться.
    search = FakeSearch([SearchOutcome()], delay=10)
    fail_stream = asyncio.Event()
    llm = FakeAutoLlm([[header(search=True, query="query"), fail_stream, LlmError()]])
    manager, messages = make_manager(llm, search)
    await start_auto(manager)
    while not search.calls:
        await asyncio.sleep(0)
    fail_stream.set()
    await finish(manager)
    assert search.cancelled == 1
    assert any(m["type"] == "search_status" and m["status"] == "cancelled" for m in messages)
    assert not any(m["type"] == "answer_done" for m in messages)
    await manager.close()


@pytest.mark.asyncio
async def test_page_budget_is_shared_and_snippets_survive_timeouts():
    # Задача 09.3/.8: до пяти результатов, три страницы, общий timeout 2,5 с.
    results = [
        {"title": f"Источник {i}", "url": f"https://example.com/{i}", "content": "Сниппет"}
        for i in range(7)
    ]

    async def search_handler(request):
        return httpx.Response(200, json={"results": results}, request=request)

    async def slow_body():
        yield "<html><body>не завершено</body></html>".encode()
        await asyncio.sleep(10)

    class Body(httpx.AsyncByteStream):
        async def __aiter__(self):
            async for value in slow_body():
                yield value

    page_calls = []

    async def page_handler(request):
        page_calls.append(request.url.path)
        if request.url.path.endswith("/0"):
            return httpx.Response(200, text="<html><body><article>Основной текст страницы для проверки извлечения.</article></body></html>", request=request)
        return httpx.Response(200, stream=Body(), request=request)

    search_http = httpx.AsyncClient(transport=httpx.MockTransport(search_handler))
    page_http = httpx.AsyncClient(transport=httpx.MockTransport(page_handler))
    settings = Settings(search_page_budget_s=0.03)
    client = SearchClient(settings, search_http=search_http, page_http=page_http)
    started = time.monotonic()
    outcome = await client.search("запрос")
    elapsed = time.monotonic() - started
    assert elapsed < 0.3
    assert len(outcome.items) == 5
    assert len(page_calls) == 3
    assert all(item.snippet == "Сниппет" for item in outcome.items)
    assert "https://example.com/1" not in outcome.pages
    await search_http.aclose()
    await page_http.aclose()


@pytest.mark.asyncio
async def test_session_remote_final_starts_auto_after_context_add_with_slow_send():
    # Задача 09 опыт 06b: интеграция Session запускает auto после полного context.add.
    gate = asyncio.Event()
    llm = FakeAutoLlm([[header(), gate], [header(), "Полный ответ."]])
    messages = []

    async def send(message):
        if message["type"] == "transcript_final":
            await asyncio.sleep(0.01)
        messages.append(message)

    class TwoFinals(FakeAsrClient):
        def __init__(self):
            super().__init__()
            self.texts = iter(("Первая часть", "вторая часть"))

        async def transcribe(self, wav):
            self.calls.append(wav)
            return next(self.texts)

    asr_client = TwoFinals()
    asr = AsrService(asr_client, health_interval_s=3600)
    asr.status = "ready"
    session = Session(
        # Тест про порядок context.add и auto, не про задачу 18: интервал монолога выключен.
        Settings(
            session_token=SecretStr("offline"),
            auto_answer_default=True,
            answer_monologue_min_interval_s=0,
        ),
        asr, send, FakeVad, answer_client=llm,
    )
    session.state = "active"
    first = AsrJob(FINAL_REMOTE, "u_remote_1", "remote", "final", b"\1\0" * 320, 0, 20_000, time.monotonic())
    second = AsrJob(FINAL_REMOTE, "u_remote_2", "remote", "final", b"\1\0" * 320, 20_000, 40_000, time.monotonic())
    await session._execute_job(first)
    first_task = session.answers.active.task
    while not llm.auto_calls:
        await asyncio.sleep(0)
    await session._execute_job(second)
    second_task = session.answers.active.task
    await asyncio.gather(first_task, second_task, return_exceptions=True)
    assert first_task.cancelled()
    assert llm.auto_calls[-1][1].text == "Первая часть вторая часть"
    assert not any(m["type"] == "answer_delta" and "AUTO/1" in m["delta"] for m in messages)
    session.context.add(FinalUtterance("u_mic_1", "mic", "реплика пользователя", 40_000, 60_000))
    before = len(llm.auto_calls)
    await session.answers.handle_auto_final("u_mic_1")
    assert len(llm.auto_calls) == before
    await asr.close()
    await session.close()


@pytest.mark.asyncio
async def test_wait_idle_observes_search_created_after_initial_event_loop_yield():
    # Задача 09.2/.8: wait_idle не завершается до AUTO/1 и созданного им поиска.
    outcome = SearchOutcome()
    from session_server.protocol import SourceItem
    outcome.items = [SourceItem(title="Документ", url="https://example.com", snippet="")]
    llm = FakeAutoLlm(
        [[header(search=True, query="query"), "Ответ."]],
        details_streams=[[DetailsChunk(False, "Подробности.")]],
    )
    search = FakeSearch([outcome])
    manager, messages = make_manager(llm, search)
    await start_auto(manager)
    await asyncio.wait_for(manager.wait_idle(), timeout=1)
    assert any(m["type"] == "answer_done" for m in messages)
    assert any(m["type"] == "sources" for m in messages)
    await manager.close()


@pytest.mark.asyncio
async def test_fast_search_waits_for_full_short_before_details_call():
    # Задача 09.4: details получает полный short даже при мгновенном поиске.
    gate = asyncio.Event()
    outcome = SearchOutcome()
    from session_server.protocol import SourceItem
    outcome.items = [SourceItem(title="Документ", url="https://example.com", snippet="")]
    llm = FakeAutoLlm(
        [[header(search=True, query="query"), gate, "Краткий ответ."]],
        details_streams=[[DetailsChunk(False, "Подробности.")]],
    )
    manager, messages = make_manager(llm, FakeSearch([outcome]))
    await start_auto(manager)
    while not any(m["type"] == "sources" for m in messages):
        await asyncio.sleep(0)
    assert llm.details_calls == []
    gate.set()
    await manager.wait_idle()
    assert llm.details_calls[0][2] == "Краткий ответ."
    await manager.close()
    # Задача 09.1/.4: один user transcript, два напоминания AUTO/1 и DETAILS/1.
    from pydantic import SecretStr
    from session_server.llm import KimiClient
    captured = []

    async def transport(request):
        import json
        captured.append(json.loads(request.content))
        if len(captured) == 1:
            text = header() + "Ответ."
        else:
            text = 'DETAILS/1 {"corrected":true}\nПодробности.'
        return httpx.Response(
            200,
            text=f'data: {{"choices":[{{"delta":{{"content":{json.dumps(text)}}}}}]}}\n\ndata: [DONE]\n\n',
            request=request,
        )

    http = httpx.AsyncClient(transport=httpx.MockTransport(transport))
    client = KimiClient(Settings(ai_api_key=SecretStr("offline")), http_client=http)
    target = item()
    auto = [piece async for piece in client.stream_auto((target,), target)]
    assert "".join(auto).startswith("AUTO/1 ")
    messages = captured[0]["messages"]
    assert [m["role"] for m in messages] == ["system", "user"]
    assert "AUTO/1 {\"needs_answer\":true" in messages[0]["content"]
    assert "AUTO/1 {\"needs_answer\":true" in messages[-1]["content"]
    details = [piece async for piece in client.stream_details(
        (target,), target, "Ответ.",
        [{"title": "Документ", "url": "https://example.com", "snippet": "", "text": "Текст"}],
    )]
    assert details[0].corrected is True
    assert "".join(piece.text for piece in details) == "Подробности."
    assert "DETAILS/1" not in "".join(piece.text for piece in details)
    await http.aclose()
