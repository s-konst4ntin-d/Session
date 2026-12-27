"""Offline-проверки задачи 09b: граница группы, «ага» после ответа, hotkey+поиск, журнал."""

from __future__ import annotations

import asyncio
import logging
import re
import time

import pytest
from pydantic import SecretStr

from session_server.answer import AnswerManager, hotkey_search_query, is_short_reply
from session_server.asr import AsrService
from session_server.context import FinalUtterance, SessionContext
from session_server.llm import DetailsChunk
from session_server.logging_config import configure_logging
from session_server.protocol import RequestAnswer, SourceItem
from session_server.scheduler import FINAL_REMOTE, AsrJob
from session_server.search import SearchOutcome
from session_server.session import Session
from session_server.settings import Settings
from tests.test_auto_search import FakeAutoLlm, FakeSearch, finish, header, item, make_manager
from tests.test_session_server import FakeAsrClient, FakeVad

MARKER = "ЗАМЕРМАРКЕР"


class HotkeyLlm(FakeAutoLlm):
    """Запоминает вызовы короткого ответа по горячей клавише."""

    def __init__(self, *args, hotkey_pieces=("Краткий ответ.",), **kwargs) -> None:
        super().__init__(*args, **kwargs)
        self.hotkey_pieces = hotkey_pieces
        self.hotkey_calls = []

    async def stream(self, context, utterance):
        self.hotkey_calls.append(utterance)
        for piece in self.hotkey_pieces:
            if isinstance(piece, asyncio.Event):
                await piece.wait()
            else:
                yield piece


def one_source() -> SearchOutcome:
    outcome = SearchOutcome()
    outcome.items = [SourceItem(title="Документ", url="https://example.com/doc", snippet="С")]
    outcome.pages["https://example.com/doc"] = "Текст страницы"
    return outcome


def types_of(messages):
    return [m["type"] for m in messages]


async def answered_manager(llm, **kwargs):
    """Вопрос u_remote_1 отвечен автоответом до answer_done."""
    manager, messages = make_manager(llm, kwargs.pop("search", None), **kwargs)
    await manager.handle_auto_final("u_remote_1")
    await finish(manager)
    assert messages[-1]["type"] == "answer_done"
    return manager, messages


def test_short_reply_normalization_and_limits():
    # Задача 09b.1: регистр, пунктуация и «ё» не мешают; длиннее 2 слов — не реплика.
    for text in ("Ага.", "ПОНЯТНО!", "так, да", "  Угу... ", "Хорошо", "Ясно?", "Ладно."):
        assert is_short_reply(text), text
    for text in ("", "...", "Ага, понятно, хорошо", "Так, дальше", "Какой срок?", "да нет"):
        assert not is_short_reply(text), text


@pytest.mark.asyncio
@pytest.mark.parametrize("reply", ["Ага.", "Понятно.", "Так.", "Да, хорошо.", "угу"])
async def test_short_reply_after_answered_question_does_not_call_kimi(reply):
    # Задача 09b.1/.5: вопрос → автоответ → «ага» → Kimi не вызывается, answer_started нет.
    llm = FakeAutoLlm([[header(), "Первый ответ."]])
    manager, messages = await answered_manager(llm, slow_send=True)
    before = list(messages)
    manager.context.add(item("u_remote_2", reply))
    await manager.handle_auto_final("u_remote_2")
    await manager.wait_idle()
    assert len(llm.auto_calls) == 1
    assert messages == before
    assert types_of(messages).count("answer_started") == 1
    assert manager.active is None
    await manager.close()


@pytest.mark.asyncio
async def test_short_reply_during_generation_does_not_supersede_running_auto():
    # Задача 09b.2/.5: «понятно» во время генерации не вытесняет автоответ.
    gate = asyncio.Event()
    llm = FakeAutoLlm([[header(), "Начало ответа. ", gate, "Конец."]])
    manager, messages = make_manager(llm, None, slow_send=True)
    await manager.handle_auto_final("u_remote_1")
    entry = manager.active
    while not any(m["type"] == "answer_delta" for m in messages):
        await asyncio.sleep(0)
    manager.context.add(item("u_remote_2", "Понятно"))
    await manager.handle_auto_final("u_remote_2")
    assert manager.active is entry
    assert "answer_cancelled" not in types_of(messages)
    gate.set()
    await finish(manager)
    assert len(llm.auto_calls) == 1
    assert messages[-1]["type"] == "answer_done"
    assert messages[-1]["short"] == "Начало ответа. Конец."
    await manager.close()


@pytest.mark.asyncio
async def test_short_reply_during_details_does_not_cancel_details():
    # Задача 09b.2: «ага» после short, но до answer_done, не отменяет поиск и подробности.
    gate = asyncio.Event()
    llm = FakeAutoLlm(
        [[header(search=True, query="q"), "Краткий."]],
        details_streams=[[gate, DetailsChunk(False, "Подробности.")]],
    )
    manager, messages = make_manager(llm, FakeSearch([one_source()]), slow_send=True)
    await manager.handle_auto_final("u_remote_1")
    while not llm.details_calls:
        await asyncio.sleep(0)
    manager.context.add(item("u_remote_2", "Ага"))
    await manager.handle_auto_final("u_remote_2")
    assert "answer_cancelled" not in types_of(messages)
    gate.set()
    await finish(manager)
    assert messages[-1]["type"] == "answer_done"
    assert messages[-1]["details"] == "Подробности."
    assert len(llm.auto_calls) == 1
    await manager.close()


@pytest.mark.asyncio
async def test_new_question_after_answered_uses_only_new_group_auto():
    # Задача 09b.1/.5: вопрос А отвечен → «ага» → вопрос Б из двух фраз → цель только Б.
    gate = asyncio.Event()
    llm = FakeAutoLlm([[header(), "Ответ А."], [header(), "Обрывок.", gate], [header(), "Ответ Б."]])
    manager, messages = await answered_manager(llm, slow_send=True)
    manager.context.add(item("u_remote_2", "ага", at=2))
    await manager.handle_auto_final("u_remote_2")
    # Вне окна продолжения (20 с после конца отвеченного вопроса): новый вопрос.
    manager.context.add(item("u_remote_3", "Теперь про договор.", at=20))
    await manager.handle_auto_final("u_remote_3")
    first_b = manager.active.task
    while len(llm.auto_calls) < 2:
        await asyncio.sleep(0)
    assert llm.auto_calls[1][1].text == "Теперь про договор."
    manager.context.add(item("u_remote_4", "Какой там срок?", at=22))
    await manager.handle_auto_final("u_remote_4")
    await asyncio.gather(first_b, manager.active.task, return_exceptions=True)
    target = llm.auto_calls[2][1].text
    assert target == "Теперь про договор. Какой там срок?"
    assert "индекс" not in target and "ага" not in target
    assert messages[-1]["short"] == "Ответ Б."
    await manager.close()


@pytest.mark.asyncio
async def test_new_question_after_answered_uses_only_new_group_hotkey():
    # Задача 09b.1: горячая клавиша после отвеченного А собирает только новые реплики Б.
    llm = HotkeyLlm([[header(), "Ответ А."]])
    manager, messages = await answered_manager(llm)
    manager.context.add(item("u_remote_2", "Ага", at=2))
    manager.context.add(item("u_remote_3", "Первая фраза Б.", at=20))
    manager.context.add(item("u_remote_4", "Вторая фраза Б?", at=22))
    await manager.handle(RequestAnswer(session_id="s_A", request_id="r_hotkey_b"))
    await finish(manager)
    assert llm.hotkey_calls[0].text == "Первая фраза Б. Вторая фраза Б?"
    assert llm.hotkey_calls[0].utterance_id == "u_remote_4"
    await manager.close()


@pytest.mark.asyncio
async def test_hotkey_without_new_replies_repeats_last_group_instead_of_error():
    # Протокол §3.1: без новых remote hotkey использует последнюю доступную группу.
    llm = HotkeyLlm([[header(), "Ответ А."]])
    manager, messages = await answered_manager(llm)
    await manager.handle(RequestAnswer(session_id="s_A", request_id="r_hotkey_repeat"))
    await finish(manager)
    assert llm.hotkey_calls[0].text == "Что такое индекс?"
    assert messages[-1]["type"] == "answer_done"
    assert "error" not in types_of(messages)
    await manager.close()


@pytest.mark.asyncio
async def test_hotkey_with_details_runs_search_and_details_after_short():
    # Задача 09b.3/.5: details=true → search_status/sources/details, short идёт первым.
    llm = HotkeyLlm(
        hotkey_pieces=("Краткий ответ.",),
        details_streams=[[DetailsChunk(False, "Подробности [1].")]],
    )
    manager, messages = make_manager(llm, FakeSearch([one_source()], delay=0.05), slow_send=True)
    await manager.handle(RequestAnswer(session_id="s_A", request_id="r_hotkey_d"))
    await finish(manager)
    kinds = types_of(messages)
    assert messages[0]["trigger"] == "hotkey"
    short_index = next(
        i for i, m in enumerate(messages) if m["type"] == "answer_delta" and m["part"] == "short"
    )
    assert short_index < kinds.index("sources")  # краткий ответ не ждёт поиск
    started = next(m for m in messages if m["type"] == "search_status")
    assert started["status"] == "started" and started["query"] == "Что такое индекс?"
    assert [m["status"] for m in messages if m["type"] == "search_status"] == ["started", "completed"]
    details = [m for m in messages if m["type"] == "answer_delta" and m["part"] == "details"]
    assert "".join(m["delta"] for m in details) == "Подробности [1]."
    assert kinds.index("sources") < messages.index(details[0])
    assert messages[-1]["type"] == "answer_done"
    assert messages[-1]["short"] == "Краткий ответ."
    assert messages[-1]["details"] == "Подробности [1]."
    assert len(llm.auto_calls) == 0 and len(llm.hotkey_calls) == 1  # без AUTO/1 и короткого вызова
    assert llm.details_calls[0][2] == "Краткий ответ."
    await manager.close()


@pytest.mark.asyncio
async def test_hotkey_without_details_has_no_search():
    # Задача 09b.3/.5: details=false → поиска и подробностей по горячей клавише нет.
    llm = HotkeyLlm()
    search = FakeSearch([one_source()])
    manager, messages = make_manager(llm, search, details=False)
    await manager.handle(RequestAnswer(session_id="s_A", request_id="r_hotkey_n"))
    await finish(manager)
    assert search.calls == [] and llm.details_calls == []
    assert not {"search_status", "sources"} & set(types_of(messages))
    assert messages[-1]["type"] == "answer_done" and "details" not in messages[-1]
    await manager.close()


def test_hotkey_search_query_is_cut_to_200_chars_at_word_boundary():
    # Задача 09b.3: запрос — текст группы вопроса, обрезанный до 200 символов.
    assert hotkey_search_query("  Какой   срок\nдавности? ") == "Какой срок давности?"
    text = " ".join(f"слово{i}" for i in range(80)) + " Какой срок исковой давности?"
    query = hotkey_search_query(text)
    assert len(query) <= 200 and query.endswith("Какой срок исковой давности?")
    assert text.endswith(query) and " " + query in text  # граница слова, без обрезанного слова


@pytest.mark.asyncio
async def test_hotkey_search_query_uses_long_group_tail_in_search_status():
    # Задача 09b.3: длинная группа → search_status.query ≤ 200 символов.
    llm = HotkeyLlm(details_streams=[[DetailsChunk(False, "П.")]])
    manager, messages = make_manager(llm, FakeSearch([one_source()]))
    manager.context.add(item("u_remote_2", "очень длинная фраза " * 30 + "Какой срок?"))
    await manager.handle(RequestAnswer(session_id="s_A", request_id="r_hotkey_long"))
    await finish(manager)
    query = next(m for m in messages if m["type"] == "search_status")["query"]
    assert 0 < len(query) <= 200 and query.endswith("Какой срок?")
    await manager.close()


@pytest.mark.asyncio
async def test_session_remote_question_then_short_reply_calls_kimi_once():
    # Задача 09b.5: через Session при медленном send «ага» после ответа не вызывает Kimi.
    llm = FakeAutoLlm([[header(), "Ответ."]])
    messages = []

    async def send(message):
        await asyncio.sleep(0.005)
        messages.append(message)

    class Texts(FakeAsrClient):
        def __init__(self):
            super().__init__()
            self.texts = iter(("Расскажите про индексы", "Ага"))

        async def transcribe(self, wav):
            self.calls.append(wav)
            return next(self.texts)

    asr = AsrService(Texts(), health_interval_s=3600)
    asr.status = "ready"
    session = Session(
        Settings(session_token=SecretStr("offline"), auto_answer_default=True),
        asr, send, FakeVad, answer_client=llm,
    )
    session.state = "active"
    pcm = b"\1\0" * 320
    await session._execute_job(
        AsrJob(FINAL_REMOTE, "u_remote_1", "remote", "final", pcm, 0, 20_000, time.monotonic())
    )
    await finish(session.answers)
    assert messages[-1]["type"] == "answer_done"
    count = len(messages)
    await session._execute_job(
        AsrJob(FINAL_REMOTE, "u_remote_2", "remote", "final", pcm, 40_000, 60_000, time.monotonic())
    )
    await session.answers.wait_idle()
    assert len(llm.auto_calls) == 1
    assert [m["type"] for m in messages[count:]] == ["transcript_final"]
    await asr.close()
    await session.close()


@pytest.mark.asyncio
async def test_logs_have_metrics_without_conversation_text(caplog):
    # Задача 09b.4/.5: INFO-метрики есть, текста реплик/ответов/запросов поиска нет.
    caplog.set_level(logging.INFO, logger="session_server")
    llm = HotkeyLlm(
        [[header(search=True, query=f"{MARKER} запрос"), f"Ответ {MARKER}."]],
        hotkey_pieces=(f"Ответ клавиши {MARKER}.",),
        details_streams=[[DetailsChunk(False, f"Подробности {MARKER}.")]],
    )
    manager, messages = make_manager(llm, FakeSearch([one_source()]))
    manager.context.add(item("u_remote_1b", f"Вопрос {MARKER}?"))
    await manager.handle_auto_final("u_remote_1b")
    await finish(manager)
    manager.context.add(item("u_remote_2", "Ага"))
    await manager.handle_auto_final("u_remote_2")
    await manager.handle(RequestAnswer(session_id="s_A", request_id="r_hotkey_log"))
    await finish(manager)
    await manager.close()
    text = caplog.text
    assert MARKER not in text
    assert any(MARKER in m.get("delta", "") for m in messages)  # маркер реально проходил по конвейеру
    for fragment in (
        "Решение автоответа", "needs_answer=True", "needs_search=True", "запрос_символов=",
        "Первый answer_delta", "от_финала_мс=", "Поиск завершён", "статус=completed",
        "источников=1", "Первая дельта подробностей", "Подробности готовы",
        "Автоответ пропущен", "Поиск для горячей клавиши", "Ответ выдан",
    ):
        assert fragment in text, fragment


def test_configure_logging_writes_info_with_time_to_stdout_once(capsys):
    # Задача 09b.4: логгеры session_server.* — INFO, stdout, формат со временем, без дублей.
    package = logging.getLogger("session_server")
    saved = (package.level, list(package.handlers))
    package.handlers = [h for h in package.handlers if not getattr(h, "_session_server_stdout", False)]
    try:
        configure_logging()
        configure_logging()
        marked = [h for h in package.handlers if getattr(h, "_session_server_stdout", False)]
        assert len(marked) == 1
        assert package.level == logging.INFO
        logging.getLogger("session_server.answer").info("метрика=%d", 7)
        logging.getLogger("session_server.answer").debug("отладка")
        out = capsys.readouterr().out
        assert re.search(r"\d{4}-\d\d-\d\d \d\d:\d\d:\d\d,\d{3} INFO session_server.answer: метрика=7", out)
        assert "отладка" not in out
    finally:
        package.setLevel(saved[0])
        package.handlers = saved[1]
