"""Offline-проверки задачи 16: продолжение вопроса после ответа и поиск на Qwen.

Время реплик — время захвата (`at` в секундах): окно продолжения считается по нему,
а не по часам сервера, поэтому тесты не зависят от скорости фейкового LLM.
"""

from __future__ import annotations

import asyncio
import time

import pytest
from pydantic import SecretStr

from session_server.answer import AnswerManager, needs_search_fallback
from session_server.asr import AsrService
from session_server.llm import DetailsChunk
from session_server.protocol import RequestAnswer
from session_server.scheduler import FINAL_REMOTE, AsrJob
from session_server.search import SearchOutcome
from session_server.session import Session
from session_server.settings import Settings
from tests.test_auto_fixes import HotkeyLlm, one_source, types_of
from tests.test_auto_search import FakeAutoLlm, FakeSearch, finish, header, item, make_manager
from tests.test_session_server import FakeAsrClient, FakeVad

Q1 = "Как решения Конституционного Суда РФ и Верховного Суда РФ влияют на толкование и применение экологических норм?"
Q2 = "Приведите примеры из судебной практики."
Q3 = "Дополнительно приведите пример из своего опыта."


def starts(messages):
    return [m for m in messages if m["type"] == "answer_started"]


async def say(manager, identifier, text, at, source="remote"):
    """Реплика попала в контекст; автоответ реагирует так же, как в Session."""
    manager.context.add(item(identifier, text, at=at, source=source))
    if source == "remote":
        await manager.handle_auto_final(identifier)


async def first_answered(llm, **kwargs):
    manager, messages = make_manager(llm, kwargs.pop("search", None), **kwargs)
    manager.context.clear()
    await say(manager, "u_remote_1", Q1, 0)
    await finish(manager)
    assert messages[-1]["type"] == "answer_done"
    return manager, messages


@pytest.mark.asyncio
async def test_three_phrases_with_pauses_and_fast_llm_give_one_full_answer():
    # Задача 16.1/.5: ответ на фразу 1 готов раньше фразы 2 (быстрый Qwen); паузы 1,2 с →
    # каждая следующая фраза продолжает вопрос, итоговый ответ один и на полный вопрос.
    llm = FakeAutoLlm(
        [[header(), "Ответ 1."], [header(), "Ответ 2."], [header(), "Итоговый ответ."]]
    )
    manager, messages = await first_answered(llm, slow_send=True)
    await say(manager, "u_remote_2", Q2, 2.2)
    await finish(manager)
    await say(manager, "u_remote_3", Q3, 4.4)
    await finish(manager)
    assert [call[1].text for call in llm.auto_calls] == [Q1, f"{Q1} {Q2}", f"{Q1} {Q2} {Q3}"]
    assert len(starts(messages)) == 3
    # Три разных запроса: клиент заменяет показанный ответ каждым новым answer_started.
    assert len({m["request_id"] for m in starts(messages)}) == 3
    assert starts(messages)[-1]["utterance_id"] == "u_remote_3"
    assert messages[-1]["type"] == "answer_done" and messages[-1]["short"] == "Итоговый ответ."
    assert messages[-1]["request_id"] == starts(messages)[-1]["request_id"]
    await manager.close()


@pytest.mark.asyncio
async def test_continuation_supersedes_answer_still_in_details():
    # Задача 16.1: краткий ответ готов, подробности ещё идут → продолжение вытесняет его
    # (answer_cancelled superseded), новый ответ строится на полном вопросе.
    gate = asyncio.Event()
    llm = FakeAutoLlm(
        [[header(search=True, query="q"), "Ответ 1."], [header(), "Полный ответ."]],
        details_streams=[[gate, DetailsChunk(False, "Подробности.")]],
    )
    manager, messages = make_manager(llm, FakeSearch([one_source()]), slow_send=True)
    manager.context.clear()
    await say(manager, "u_remote_1", Q1, 0)
    while not llm.details_calls:
        await asyncio.sleep(0)
    first_request = manager.active.request.request_id
    await say(manager, "u_remote_2", Q2, 2.2)
    gate.set()  # подробности нового ответа (запасной поиск п. 3) не ждут
    await finish(manager)
    cancelled = [m for m in messages if m["type"] == "answer_cancelled"]
    assert [(m["request_id"], m["reason"]) for m in cancelled] == [(first_request, "superseded")]
    assert llm.auto_calls[1][1].text == f"{Q1} {Q2}"
    assert messages[-1]["type"] == "answer_done" and messages[-1]["short"] == "Полный ответ."
    await manager.close()


@pytest.mark.asyncio
async def test_phrase_after_window_is_new_question():
    # Задача 16.1/.5: реплика через 6 с после конца ответа — новый вопрос (граница 09b).
    llm = FakeAutoLlm([[header(), "Ответ 1."], [header(), "Ответ 2."]])
    manager, messages = await first_answered(llm)
    await say(manager, "u_remote_2", Q2, 1 + 6)
    await finish(manager)
    assert llm.auto_calls[1][1].text == Q2
    await manager.close()


@pytest.mark.asyncio
async def test_window_boundary_is_inclusive_four_seconds():
    # Задача 16.1: ровно 4 с — ещё продолжение, 4,1 с — уже нет.
    for gap, expected in ((4.0, f"{Q1} {Q2}"), (4.1, Q2)):
        llm = FakeAutoLlm([[header(), "Ответ 1."], [header(), "Ответ 2."]])
        manager, _ = await first_answered(llm)
        await say(manager, "u_remote_2", Q2, 1 + gap)
        await finish(manager)
        assert llm.auto_calls[1][1].text == expected, gap
        await manager.close()


@pytest.mark.asyncio
async def test_significant_mic_between_phrases_starts_new_question():
    # Задача 16.1/.5: пользователь сказал значимую реплику — следующая фраза новый вопрос.
    llm = FakeAutoLlm([[header(), "Ответ 1."], [header(), "Ответ 2."]])
    manager, messages = await first_answered(llm)
    await say(manager, "u_mic_1", "Да, давайте сначала разберём первый пункт.", 1.5, source="mic")
    await say(manager, "u_remote_2", Q2, 2.2)
    await finish(manager)
    assert llm.auto_calls[1][1].text == Q2
    await manager.close()


@pytest.mark.asyncio
async def test_filler_mic_does_not_break_continuation():
    # Задача 16.1: «угу» пользователя не значимая реплика и продолжение не прерывает.
    llm = FakeAutoLlm([[header(), "Ответ 1."], [header(), "Ответ 2."]])
    manager, messages = await first_answered(llm)
    await say(manager, "u_mic_1", "Угу", 1.5, source="mic")
    await say(manager, "u_remote_2", Q2, 2.2)
    await finish(manager)
    assert llm.auto_calls[1][1].text == f"{Q1} {Q2}"
    await manager.close()


@pytest.mark.asyncio
@pytest.mark.parametrize("reply", ["Ага.", "Понятно", "Так, да"])
async def test_short_reply_in_window_does_nothing_and_is_not_in_question(reply):
    # Задача 16.1/.5: «ага» в окне — Kimi/Qwen не вызываются, ответ остаётся; следующая
    # содержательная фраза в окне продолжает вопрос, но «ага» в целевой текст не входит.
    llm = FakeAutoLlm([[header(), "Ответ 1."], [header(), "Ответ 2."]])
    manager, messages = await first_answered(llm, slow_send=True)
    before = list(messages)
    await say(manager, "u_remote_2", reply, 2.0)
    await manager.wait_idle()
    assert len(llm.auto_calls) == 1 and messages == before and manager.active is None
    await say(manager, "u_remote_3", Q2, 3.5)
    await finish(manager)
    assert llm.auto_calls[1][1].text == f"{Q1} {Q2}"
    await manager.close()


@pytest.mark.asyncio
async def test_continuation_window_chains_from_last_answered_phrase():
    # Задача 16.1: окно считается от конца последней отвеченной реплики, поэтому длинный
    # вопрос из нескольких фраз (по 3 с паузы) склеивается целиком, а пауза >4 с рвёт его.
    # Задача 18: фразы-продолжения («Дополнительно…», «И ещё…»), а не несвязанные.
    llm = FakeAutoLlm([[header(), "О1."], [header(), "О2."], [header(), "О3."], [header(), "О4."]])
    manager, _ = await first_answered(llm)
    manager.monologue_min_interval_s = 0  # тест про границу группы, не про интервал (18)
    await say(manager, "u_remote_2", "Дополнительно уточните второй пункт.", 4.0)
    await finish(manager)
    await say(manager, "u_remote_3", "И ещё третий пункт.", 8.0)
    await finish(manager)
    await say(manager, "u_remote_4", "Фраза четыре.", 14.0)
    await finish(manager)
    assert llm.auto_calls[2][1].text == f"{Q1} Дополнительно уточните второй пункт. И ещё третий пункт."
    assert llm.auto_calls[3][1].text == "Фраза четыре."
    await manager.close()


@pytest.mark.asyncio
async def test_hotkey_after_answer_uses_full_continued_question():
    # Задача 16.1: горячая клавиша после продолжения собирает ту же группу.
    llm = HotkeyLlm([[header(), "Ответ 1."]], hotkey_pieces=("Ответ клавиши.",))
    manager, messages = await first_answered(llm, details=False)
    manager.context.add(item("u_remote_2", Q2, at=2.2))
    await manager.handle(RequestAnswer(session_id="s_A", request_id="r_hotkey_c"))
    await finish(manager)
    assert llm.hotkey_calls[0].text == f"{Q1} {Q2}"
    await manager.close()


@pytest.mark.asyncio
async def test_continue_window_zero_disables_continuation():
    # Задача 16: question_continue_s=0 возвращает поведение 09b (граница после отвеченного).
    llm = FakeAutoLlm([[header(), "Ответ 1."], [header(), "Ответ 2."]])
    manager, messages = await first_answered(llm)
    manager.question_continue_us = 0
    await say(manager, "u_remote_2", Q2, 2.2)
    await finish(manager)
    assert llm.auto_calls[1][1].text == Q2
    await manager.close()


@pytest.mark.asyncio
async def test_session_three_finals_with_slow_send_merge_into_one_question():
    # Задача 16.5 через Session: три финала с паузами 1,2 с, медленный send, быстрый LLM.
    llm = FakeAutoLlm([[header(), "О1."], [header(), "О2."], [header(), "Итог."]])
    messages = []

    async def send(message):
        await asyncio.sleep(0.005)
        messages.append(message)

    class Texts(FakeAsrClient):
        def __init__(self):
            super().__init__()
            self.texts = iter((Q1, Q2, Q3))

        async def transcribe(self, wav):
            self.calls.append(wav)
            return next(self.texts)

    asr = AsrService(Texts(), health_interval_s=3600)
    asr.status = "ready"
    session = Session(
        Settings(session_token=SecretStr("offline"), auto_answer_default=True),
        asr, send, FakeVad, answer_client=llm,
    )
    assert session.answers.question_continue_us == 4_000_000
    session.state = "active"
    pcm = b"\1\0" * 320
    for number, (start_s, end_s) in enumerate(((0.0, 3.0), (4.2, 6.0), (7.2, 9.0)), 1):
        await session._execute_job(
            AsrJob(
                FINAL_REMOTE, f"u_remote_{number}", "remote", "final", pcm,
                round(start_s * 1e6), round(end_s * 1e6), time.monotonic(),
            )
        )
        await finish(session.answers)
    assert [call[1].text for call in llm.auto_calls] == [Q1, f"{Q1} {Q2}", f"{Q1} {Q2} {Q3}"]
    assert messages[-1]["type"] == "answer_done" and messages[-1]["short"] == "Итог."
    await asr.close()
    await session.close()


# ---------- поиск на Qwen: запасной путь (п. 3) ----------


FACTUAL = [
    Q1,
    "Приведите примеры из судебной практики по экологическим спорам.",
    "Расскажите, какой срок исковой давности установлен Гражданским кодексом?",
    "Объясните, чем отличается ООО от АО и какие нормы их регулируют?",
    "Что такое индексы в PostgreSQL и как они работают?",
]
EVERYDAY = [
    "Во сколько мы завтра созвонимся?",
    "Как твои дела, всё нормально?",
    "Ты уже отправил мне ту презентацию?",
    "Давай перенесём встречу на пятницу, тебе удобно?",
    "Можешь, пожалуйста, меня слышно?",
    # Бытовые фразы из ревью: раньше ловились «закон\w*», «стандарт\w*» и глаголами просьб.
    "Ты уже закончил с отчётом, который я просил на неделе?",
    "Когда ты закончишь делать этот отчёт для заказчика?",
    "Расскажи, как у вас прошли выходные в горах?",
    "Назовите время, когда вам будет удобно созвониться?",
    "Опиши, что у тебя по этой задаче на сегодня?",
    "Объясни, почему ты не пришёл вчера на встречу?",
    "Это стандартная ситуация для вашей команды, да?",
]


@pytest.mark.parametrize("text", FACTUAL)
def test_search_fallback_triggers_on_factual_questions(text):
    # Задача 16.3: фактический вопрос достаточной длины запускает запасной поиск.
    assert needs_search_fallback(text)


@pytest.mark.parametrize("text", EVERYDAY + ["Ага", "Расскажите.", "Что такое?", "Приведите"])
def test_search_fallback_skips_everyday_and_short_phrases(text):
    # Задача 16.3: бытовые вопросы и короткие реплики поиск не запускают.
    assert not needs_search_fallback(text)


@pytest.mark.asyncio
async def test_fallback_starts_search_when_model_says_no_search():
    # Задача 16.3: Qwen поставил needs_search=false, подробности включены, вопрос
    # фактический → поиск идёт по тексту группы, подробности приходят.
    llm = FakeAutoLlm(
        [[header(search=False), "Краткий ответ."]],
        details_streams=[[DetailsChunk(False, "Подробности [1].")]],
    )
    search = FakeSearch([one_source()])
    manager, messages = make_manager(llm, search, slow_send=True)
    manager.search_fallback = True
    manager.context.clear()
    await say(manager, "u_remote_1", Q1, 0)
    await finish(manager)
    assert search.calls == [Q1]
    assert messages[-1]["type"] == "answer_done" and messages[-1]["details"] == "Подробности [1]."
    assert "search_status" in types_of(messages) and "sources" in types_of(messages)
    await manager.close()


@pytest.mark.asyncio
async def test_fallback_not_used_for_everyday_or_when_details_off_or_no_answer():
    # Задача 16.3: запасной поиск — только при details=true и needs_answer=true и
    # только для фактического вопроса; model-driven поиск не дублируется.
    for text, kwargs, streams in (
        (EVERYDAY[0], {}, [[header(), "Ответ."]]),
        (Q1, {"details": False}, [[header(), "Ответ."]]),
        (Q1, {}, [[header(answer=False)]]),
    ):
        llm = FakeAutoLlm(streams)
        search = FakeSearch([SearchOutcome()])
        manager, messages = make_manager(llm, search, **kwargs)
        manager.search_fallback = True
        manager.context.clear()
        await say(manager, "u_remote_1", text, 0)
        await finish(manager)
        assert not search.calls, (text, kwargs)
        await manager.close()
    llm = FakeAutoLlm([[header(search=True, query="свой запрос"), "Ответ."]])
    search = FakeSearch([SearchOutcome()])
    manager, messages = make_manager(llm, search)
    manager.search_fallback = True
    manager.context.clear()
    await say(manager, "u_remote_1", Q1, 0)
    await finish(manager)
    assert search.calls == ["свой запрос"]
    await manager.close()


def test_prompt_and_reminder_header_examples_are_valid_auto1():
    # Задача 16.3: примеры заголовка в подсказке и напоминании проходят строгий разбор
    # и содержат оба варианта (с поиском и без), иначе модель копирует только «false».
    from pathlib import Path

    from session_server import llm
    from session_server.auto_header import parse_header_line

    prompt = (Path(llm.__file__).parent / "prompts" / "answer_auto.md").read_text(encoding="utf-8")
    for source in (prompt, llm.AUTO_REMINDER):
        lines = [line for line in source.splitlines() if line.startswith("AUTO/1 {")]
        parsed = [parse_header_line(line) for line in lines]
        assert {header.needs_search for header in parsed} == {False, True}
        assert all(header.search_query for header in parsed if header.needs_search)


@pytest.mark.asyncio
async def test_fallback_is_off_by_default():
    # Задача 16.3 (решение ревью): при настройках по умолчанию запасной путь не
    # вызывается — модель сказала needs_search=false, поиска нет даже на фактическом вопросе.
    assert Settings(_env_file=None).answer_search_fallback is False
    llm = FakeAutoLlm([[header(search=False), "Краткий ответ."]])
    search = FakeSearch([one_source()])
    manager, messages = make_manager(llm, search)  # search_fallback по умолчанию
    assert manager.search_fallback is False
    manager.context.clear()
    await say(manager, "u_remote_1", Q1, 0)
    await finish(manager)
    assert not search.calls
    assert "search_status" not in types_of(messages)
    assert messages[-1]["type"] == "answer_done" and "details" not in messages[-1]
    await manager.close()


@pytest.mark.asyncio
async def test_session_passes_fallback_setting_to_manager():
    # Задача 16.3: настройка ANSWER_SEARCH_FALLBACK доходит до AnswerManager.
    async def send(message):
        pass

    for value in (False, True):
        asr = AsrService(FakeAsrClient(), health_interval_s=3600)
        session = Session(
            Settings(_env_file=None, session_token=SecretStr("offline"), answer_search_fallback=value),
            asr, send, FakeVad, answer_client=FakeAutoLlm([]),
        )
        assert session.answers.search_fallback is value
        await session.close()
        await asr.close()
