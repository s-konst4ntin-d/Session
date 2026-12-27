"""Offline-проверки задачи 18 (часть A): граница вопроса по смыслу, непрерывная речь.

Решение пользователя 2026-11-30: длинные вопросы и вопросы с запинками не
обрезаются; единственный предел по времени — мягкие 120 с (защита от бесконечного
монолога), при нём группа закрывается, а начало не отбрасывается.
Время реплик — время захвата (секунды), как в test_question_continue.
"""

from __future__ import annotations

import asyncio
import logging

import pytest
from pydantic import SecretStr

from session_server.answer import AnswerManager, is_continuation_phrase, is_question_like
from session_server.asr import AsrService
from session_server.context import FinalUtterance, SessionContext
from session_server.session import Session
from session_server.settings import Settings
from tests.test_auto_search import FakeAutoLlm, finish, header
from tests.test_question_continue import Q1, Q2, Q3
from tests.test_session_server import FakeAsrClient, FakeVad


def phrase(identifier: str, text: str, start: float, length: float = 1.0, source: str = "remote"):
    begin = round(start * 1_000_000)
    return FinalUtterance(identifier, source, text, begin, begin + round(length * 1_000_000))


class FakeClock:
    def __init__(self) -> None:
        self.now = 0.0

    def __call__(self) -> float:
        return self.now


def make(llm=None, **kwargs):
    context = SessionContext()
    messages = []

    async def send(message):
        messages.append(message)

    manager = AnswerManager(
        "s_A", context, llm or FakeAutoLlm([[header(), "Ответ."]]), send,
        auto_answer=True, **kwargs,
    )
    return manager, messages


async def say(manager, utterance):
    manager.context.add(utterance)
    await manager.handle_auto_final(utterance.utterance_id)


def texts(group):
    return [item.text for item in group]


# Длинный вопрос ~50 с: запинки, паузы, «?» только в самом конце (п. A1, A4).
STUMBLING_QUESTION = [
    "Ну... значит, э-э, у нас есть система распределённой обработки данных.",
    "Она, как бы, состоит из нескольких модулей.",
    "Так вот, модули общаются через очередь сообщений.",
    "Эм... Ну вот.",
    "Иногда сообщения приходят в другом порядке, чем отправлялись.",
    "Как вы считаете, какой подход к упорядочиванию надёжнее в такой системе?",
]


def stumbling_items():
    return [
        phrase(f"u_remote_{number}", text, number * 9.0, 5.0)
        for number, text in enumerate(STUMBLING_QUESTION, 1)
    ]


@pytest.mark.asyncio
async def test_long_question_with_stumbles_is_one_group_entirely():
    # A1/A4: 6 фраз за ~50 с, «?» только в конце → одна группа целиком, начало не отброшено.
    manager, _ = make()
    items = stumbling_items()
    for item in items:
        manager.context.add(item)
    group = manager._question_group(manager.context.items)
    assert texts(group) == STUMBLING_QUESTION
    assert (group[-1].t_end - group[0].t_start) / 1e6 > 40
    await manager.close()


@pytest.mark.asyncio
async def test_long_question_with_stumbles_reaches_model_in_full_through_auto():
    # A1/A4: автоответ на последней фразе получает весь вопрос, а не хвост.
    llm = FakeAutoLlm([[header(), "Ответ."]])
    manager, _ = make(llm, monologue_min_interval_s=0)
    for item in stumbling_items():
        await say(manager, item)
        if manager.active is not None:
            await finish(manager)
    assert llm.auto_calls[-1][1].text == " ".join(STUMBLING_QUESTION)
    await manager.close()


@pytest.mark.asyncio
async def test_continuous_monologue_150s_closes_at_soft_limit_without_trimming_start(caplog):
    # A1/A4: монолог 150 с без вопросов: до 120 с группа растёт целиком (начало на месте),
    # на 120 с закрывается, следующие реплики — новая группа; причина в INFO-логе без текста.
    manager, _ = make()
    items = [
        phrase(f"u_remote_{number}", f"Мы продолжаем разбирать тему, часть {number}.", number * 10.0, 10.0)
        for number in range(15)
    ]
    groups = []
    with caplog.at_level(logging.INFO, logger="session_server.answer"):
        for item in items:
            manager.context.add(item)
            reasons: list[str] = []
            groups.append(manager._question_group(manager.context.items, reasons=reasons))
            if reasons:
                manager._log_group_reasons(reasons, manager._merge_group(groups[-1]))
    # 12 реплик по 10 с = ровно 120 с: ещё одна группа, первая реплика на месте.
    assert [item.utterance_id for item in groups[11]] == [f"u_remote_{n}" for n in range(12)]
    assert (groups[11][-1].t_end - groups[11][0].t_start) / 1e6 == 120
    # 13-я реплика превысила бы предел: группа закрыта, она начинает новую.
    assert [item.utterance_id for item in groups[12]] == ["u_remote_12"]
    assert [item.utterance_id for item in groups[14]] == ["u_remote_12", "u_remote_13", "u_remote_14"]
    log = "\n".join(record.getMessage() for record in caplog.records)
    assert "лимит длины" in log and "Мы продолжаем" not in log
    await manager.close()


@pytest.mark.asyncio
async def test_question_answered_then_unrelated_phrase_in_2s_is_new_group(caplog):
    # A1/A4: «вопрос? → ответ → несвязанная фраза через 2 с» → новая группа (окно 4 с не склеивает).
    llm = FakeAutoLlm([[header(), "Ответ 1."], [header(), "Ответ 2."]])
    manager, _ = make(llm)  # интервал монолога по умолчанию: новая группа не ограничивается
    await say(manager, phrase("u_remote_1", "Что такое индекс в базе данных?", 0))
    await finish(manager)
    with caplog.at_level(logging.INFO, logger="session_server.answer"):
        await say(manager, phrase("u_remote_2", "Сегодня на улице хорошая погода.", 3))
        await finish(manager)
    assert llm.auto_calls[1][1].text == "Сегодня на улице хорошая погода."
    log = "\n".join(record.getMessage() for record in caplog.records)
    assert "новый вопрос" in log and "погода" not in log
    await manager.close()


@pytest.mark.asyncio
async def test_question_answered_then_pause_beyond_window_logs_pause(caplog):
    # A3: причина «пауза» (окно продолжения истекло) попадает в лог.
    llm = FakeAutoLlm([[header(), "Ответ 1."], [header(), "Ответ 2."]])
    manager, _ = make(llm)
    await say(manager, phrase("u_remote_1", Q1, 0))
    await finish(manager)
    with caplog.at_level(logging.INFO, logger="session_server.answer"):
        await say(manager, phrase("u_remote_2", Q2, 7))
        await finish(manager)
    assert llm.auto_calls[1][1].text == Q2
    assert "пауза" in "\n".join(record.getMessage() for record in caplog.records)
    await manager.close()


@pytest.mark.asyncio
async def test_task16_multiphrase_question_is_one_group_without_and_with_answer():
    # A1/A4 (регрессия 16): «Как…? Приведите примеры… Дополнительно приведите пример…» — одна
    # группа и без ответа между фразами, и когда ответ выдан на каждую фразу.
    manager, _ = make()
    for number, (text, start) in enumerate(((Q1, 0), (Q2, 2.2), (Q3, 4.4)), 1):
        manager.context.add(phrase(f"u_remote_{number}", text, start))
    assert texts(manager._question_group(manager.context.items)) == [Q1, Q2, Q3]
    await manager.close()

    llm = FakeAutoLlm([[header(), "О1."], [header(), "О2."], [header(), "Итог."]])
    manager, _ = make(llm, monologue_min_interval_s=0)
    for number, (text, start) in enumerate(((Q1, 0), (Q2, 2.2), (Q3, 4.4)), 1):
        await say(manager, phrase(f"u_remote_{number}", text, start))
        await finish(manager)
    assert llm.auto_calls[-1][1].text == f"{Q1} {Q2} {Q3}"
    await manager.close()


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "follow_up",
    [
        "И ещё чем он отличается от хеша?",
        "и ещё чем он отличается от хеша",
        "А также объясните, когда он не нужен.",
        "При этом учтите нагрузку на запись.",
        "В том числе для составных ключей.",
        "Ну... значит, э-э.",
    ],
)
async def test_question_then_follow_up_is_one_group(follow_up):
    # A1/A4: «вопрос? → и ещё уточнение» (и запинка после вопроса) — одна группа.
    manager, _ = make()
    manager.context.add(phrase("u_remote_1", "Что такое индекс в базе данных?", 0))
    manager.context.add(phrase("u_remote_2", follow_up, 6))
    group = manager._question_group(manager.context.items)
    assert [item.utterance_id for item in group] == ["u_remote_1", "u_remote_2"]
    await manager.close()


@pytest.mark.asyncio
async def test_question_then_unrelated_phrase_without_answer_is_new_group():
    # A1: закрытие по смыслу работает и без выданного ответа (ответ ещё формируется).
    manager, _ = make()
    manager.context.add(phrase("u_remote_1", "Что такое индекс в базе данных?", 0))
    manager.context.add(phrase("u_remote_2", "Сегодня на улице хорошая погода.", 6))
    group = manager._question_group(manager.context.items)
    assert [item.utterance_id for item in group] == ["u_remote_2"]
    await manager.close()


@pytest.mark.asyncio
async def test_short_reply_between_question_and_follow_up_does_not_close_group():
    # A1 + 09b: «ага» группу не закрывает и не открывает.
    manager, _ = make()
    manager.context.add(phrase("u_remote_1", "Что такое индекс в базе данных?", 0))
    manager.context.add(phrase("u_remote_2", "Ага", 3))
    manager.context.add(phrase("u_remote_3", "И ещё чем он отличается от хеша?", 5))
    group = manager._question_group(manager.context.items)
    assert [item.utterance_id for item in group] == ["u_remote_1", "u_remote_2", "u_remote_3"]
    await manager.close()


@pytest.mark.asyncio
async def test_monologue_same_group_restart_throttled_and_question_not(caplog):
    # A2/A4: повторный автоответ на ту же группу монолога — не чаще раза в 10 с (часы
    # сервера); реплика-вопрос интервалом не ограничивается; отложенный запуск
    # заменяется более поздней фразой.
    llm = FakeAutoLlm([[header(answer=False)]] * 5)
    clock = FakeClock()
    manager, _ = make(llm, clock=clock)
    lines = [
        (0.0, "Сегодня мы разбираем устройство двигателя."),
        (3.0, "Начнём с системы впрыска топлива."),
        (6.0, "Дальше посмотрим на систему охлаждения."),
        (11.0, "Теперь перейдём к трансмиссии автомобиля."),
        (12.0, "Что такое сцепление в коробке передач?"),
    ]
    with caplog.at_level(logging.INFO, logger="session_server.answer"):
        for number, (now, text) in enumerate(lines, 1):
            clock.now = now
            await say(manager, phrase(f"u_remote_{number}", text, now))
            if manager.active is not None:
                await finish(manager)
    called = [call[1].utterance_id for call in llm.auto_calls]
    assert called == ["u_remote_1", "u_remote_4", "u_remote_5"]
    assert "монолог без вопросов" in "\n".join(record.getMessage() for record in caplog.records)
    await manager.close()


@pytest.mark.asyncio
async def test_monologue_last_phrase_is_not_lost_deferred_start():
    # Ревью 18 (б): последняя фраза монолога, пропущенная троттлингом, запускается
    # отложенно по истечении интервала (реальные часы, интервал 0,2 с) на всю группу.
    llm = FakeAutoLlm([[header(answer=False)]] * 4)
    manager, _ = make(llm, monologue_min_interval_s=0.2)
    await say(manager, phrase("u_remote_1", "Сегодня мы разбираем устройство двигателя.", 0))
    await finish(manager)
    await say(manager, phrase("u_remote_2", "Начнём с системы впрыска топлива.", 3))
    await say(manager, phrase("u_remote_3", "Дальше посмотрим на систему охлаждения.", 6))
    assert len(llm.auto_calls) == 1  # вторая и третья пока отложены
    for _ in range(100):
        await asyncio.sleep(0.01)
        if len(llm.auto_calls) == 2:
            break
    await finish(manager)
    assert len(llm.auto_calls) == 2
    last = llm.auto_calls[1][1]
    assert last.utterance_id == "u_remote_3"
    assert last.text.startswith("Сегодня мы разбираем") and "охлаждения" in last.text
    await manager.close()


@pytest.mark.asyncio
async def test_monologue_new_group_after_answer_is_not_throttled():
    # Ревью 18 (б): несвязанная фраза после ответа открывает новую группу и троттлингом
    # не ограничивается (интервал по умолчанию 10 с, часы не двигаются).
    llm = FakeAutoLlm([[header(), "Ответ 1."], [header(answer=False)]])
    manager, _ = make(llm, clock=FakeClock())
    await say(manager, phrase("u_remote_1", "Что такое индекс в базе данных?", 0))
    await finish(manager)
    await say(manager, phrase("u_remote_2", "Сегодня на улице хорошая погода.", 3))
    await finish(manager)
    assert [call[1].text for call in llm.auto_calls] == [
        "Что такое индекс в базе данных?",
        "Сегодня на улице хорошая погода.",
    ]
    await manager.close()


@pytest.mark.asyncio
async def test_deferred_start_cancelled_on_close():
    # Отложенный запуск не переживает закрытие менеджера.
    llm = FakeAutoLlm([[header(answer=False)]] * 3)
    manager, _ = make(llm, monologue_min_interval_s=0.2)
    await say(manager, phrase("u_remote_1", "Сегодня мы разбираем устройство двигателя.", 0))
    await finish(manager)
    await say(manager, phrase("u_remote_2", "Начнём с системы впрыска топлива.", 3))
    task = manager._deferred_task
    assert task is not None
    await manager.close()
    await asyncio.sleep(0.3)
    assert task.cancelled() and len(llm.auto_calls) == 1


@pytest.mark.asyncio
async def test_chars_limit_logs_reason_and_drops_start(caplog):
    # Ревью 18 (а): ANSWER_QUESTION_MAX_CHARS отбрасывает начало, но пишет причину в INFO.
    manager, _ = make(question_max_chars=100)
    manager.context.add(phrase("u_remote_1", "а" * 80, 0))
    manager.context.add(phrase("u_remote_2", "б" * 80, 2))
    reasons: list[str] = []
    group = manager._question_group(manager.context.items, reasons=reasons)
    assert [item.utterance_id for item in group] == ["u_remote_2"]
    assert "лимит символов" in reasons
    await manager.close()


@pytest.mark.asyncio
async def test_narrative_lead_in_then_question_is_one_group():
    # Ревью 18 BLOCKER 1: подводка «Когда мы проектировали…» → «Как бы вы её решили?» — один вопрос.
    manager, _ = make()
    manager.context.add(
        phrase("u_remote_1", "Когда мы проектировали систему, столкнулись с проблемой нагрузки.", 0, 5)
    )
    manager.context.add(phrase("u_remote_2", "Что касается архитектуры, у нас микросервисы на Go.", 6, 5))
    manager.context.add(phrase("u_remote_3", "Как бы вы её решили?", 12, 3))
    group = manager._question_group(manager.context.items)
    assert [item.utterance_id for item in group] == ["u_remote_1", "u_remote_2", "u_remote_3"]
    await manager.close()


@pytest.mark.asyncio
async def test_monologue_interval_zero_disables_throttle():
    # A2: ANSWER_MONOLOGUE_MIN_INTERVAL_S=0 — каждая фраза запускает автоответ, как раньше.
    llm = FakeAutoLlm([[header(answer=False)]] * 3)
    manager, _ = make(llm, monologue_min_interval_s=0)
    for number in range(3):
        await say(manager, phrase(f"u_remote_{number}", f"Мы продолжаем тему, часть {number}.", number))
        if manager.active is not None:
            await finish(manager)
    assert len(llm.auto_calls) == 3
    await manager.close()


@pytest.mark.parametrize(
    "text",
    [
        "Что такое индекс?",
        "Приведите примеры из судебной практики.",
        "Расскажите подробнее про второй пункт",
        "Объясни, как это работает.",
        "Почему так происходит и что с этим делать.",
        "А зачем нам это нужно",
        "Скажем, мы начали. Что такое сборщик мусора",
        "Как работает сборщик мусора?",
        "Когда вы приедете?",
    ],
)
def test_question_like_detects_questions_and_requests(text):
    # A1: «?», просьбы, «что такое», вопросительное слово в начале предложения.
    assert is_question_like(text)


@pytest.mark.parametrize(
    "text",
    [
        "Сегодня мы разбираем устройство двигателя.",
        "Как видите, это работает.",  # вводная «как видите/известно/правило» — не вопрос
        "Как известно, сборщик мусора работает в фоне.",
        "Как правило, нагрузка растёт к вечеру.",
        "Как бы.",
        "Мы посмотрим, как это работает на практике.",
        "Мы разберём, что такое индекс, позже.",
        "Ну... значит, э-э.",
        "",
        # Повествовательные предложения с вопросительным словом в начале (ревью 18, BLOCKER 1).
        "Когда мы проектировали систему, столкнулись с проблемой нагрузки.",
        "Что касается архитектуры, у нас микросервисы на Go.",
        "Где-то год назад мы перешли на новую базу.",
        "Кто-то из коллег предложил другой подход.",
        "Как только мы запустили сервис, нагрузка выросла.",
        "Чем больше нагрузка, тем дольше ответ.",
        "Сколько бы мы ни старались, очередь росла.",
        "Почему-то это всегда ломается по пятницам.",
        "Как-то раз мы потеряли данные.",
        "Когда проект был запущен, всё работало.",
    ],
)
def test_question_like_ignores_monologue_and_stumbles(text):
    assert not is_question_like(text)


@pytest.mark.parametrize(
    "text",
    [
        "И ещё уточнение.",
        "А также про исключения.",
        "А ещё про сроки.",
        "Дополнительно приведите пример из своего опыта.",
        "Приведите примеры из судебной практики.",
        "Пожалуйста, расскажите подробнее.",
        "Кроме того, нужны сроки.",
        "То есть как именно?",
        "Например, в трудовом праве.",
        "и ещё сроки",
        "Ну, значит, смотрите.",
        "Значит, приведите примеры.",
        "Учтите нагрузку на запись.",
        "Обратите внимание на сроки.",
        "Имейте в виду исключения.",
        "Пожалуйста, учтите это.",
    ],
)
def test_continuation_phrases(text):
    assert is_continuation_phrase(text)


@pytest.mark.parametrize(
    "text",
    ["Сегодня на улице хорошая погода.", "Почему небо голубое?", "Давайте перейдём к другой теме."],
)
def test_unrelated_phrases_are_not_continuations(text):
    assert not is_continuation_phrase(text)


def test_settings_defaults_and_session_passes_limits():
    # A3: ANSWER_QUESTION_MAX_SPAN_S=120, ANSWER_MONOLOGUE_MIN_INTERVAL_S=10; доходят до менеджера.
    defaults = Settings(_env_file=None)
    assert defaults.answer_question_max_span_s == 120
    assert defaults.answer_monologue_min_interval_s == 10
    assert not hasattr(defaults, "answer_question_max_age_s")


@pytest.mark.asyncio
async def test_session_passes_span_and_interval_to_manager():
    async def send(message):
        pass

    asr = AsrService(FakeAsrClient(), health_interval_s=3600)
    session = Session(
        Settings(
            _env_file=None,
            session_token=SecretStr("offline"),
            answer_question_max_span_s=77,
            answer_monologue_min_interval_s=3,
        ),
        asr, send, FakeVad, answer_client=FakeAutoLlm([]),
    )
    assert session.answers.question_max_span_us == 77_000_000
    assert session.answers.monologue_min_interval_s == 3
    await session.close()
    await asr.close()
