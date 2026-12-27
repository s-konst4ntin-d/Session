"""Offline-проверки задачи 19.1: речь «Вы» поверх собеседника и эхо не разрывают вопрос.

Время реплик — время захвата в секундах (как в test_continuous_speech). Порядок в
контексте — порядок появления финалов, он не обязан совпадать с порядком по времени.
"""

from __future__ import annotations

import logging

import pytest
from pydantic import SecretStr

from session_server.answer import is_echo, overlap_us
from session_server.asr import AsrService
from session_server.session import Session
from session_server.settings import Settings
from session_server.vad import SpeechSegment
from tests.test_auto_search import FakeAutoLlm, finish, header
from tests.test_continuous_speech import make, phrase, say, texts
from tests.test_question_continue import Q1, Q2, Q3
from tests.test_session_server import FakeAsrClient, FakeVad

# Реплики Вы длиннее допуска и не похожи на слова собеседника.
YOU_1 = "Так, мне надо подумать над формулировкой, давайте я сначала вспомню практику"
YOU_2 = "Погодите, сейчас найду нужную статью в кодексе и вернусь"
YOU_3 = "Хорошо, записываю вопрос себе в заметки"


def question_items():
    """Вопрос из трёх фраз собеседника с паузами 1,5 с между ними."""
    return [
        phrase("u_remote_1", Q1, 0.0, 6.0),
        phrase("u_remote_2", Q2, 7.5, 3.0),
        phrase("u_remote_3", Q3, 11.5, 3.0),
    ]


def group_of(manager, reasons=None):
    return manager._question_group(manager.context.items, reasons=reasons)


@pytest.mark.asyncio
async def test_long_mic_speech_over_three_remote_phrases_keeps_one_group(caplog):
    # 19.1.1/.6: длинные реплики mic идут одновременно с тремя фразами собеседника
    # (в т. ч. 10–12 с «принудительные») → вопрос остаётся одной группой.
    manager, _ = make()
    r1, r2, r3 = question_items()
    for item in (
        r1,
        phrase("u_mic_1", YOU_1, 1.0, 10.3, "mic"),
        r2,
        phrase("u_mic_2", YOU_2, 8.0, 3.6, "mic"),
        r3,
        phrase("u_mic_3", YOU_3, 11.0, 12.0, "mic"),
    ):
        manager.context.add(item)
    reasons: list[str] = []
    group = group_of(manager, reasons)
    assert texts(group) == [Q1, Q2, Q3]
    assert "значимая реплика Вы" not in reasons
    assert "перекрытие игнорировано" in reasons
    with caplog.at_level(logging.INFO, logger="session_server.answer"):
        manager._log_group_reasons(reasons, manager._merge_group(group))
    log = "\n".join(record.getMessage() for record in caplog.records)
    assert "перекрытие игнорировано" in log and "Что такое" not in log and YOU_1 not in log
    await manager.close()


@pytest.mark.asyncio
async def test_auto_answer_gets_whole_question_despite_overlapping_mic():
    # 19.1.1: автоответ на последней фразе получает весь вопрос, а не хвост «Дополнительно…».
    llm = FakeAutoLlm([[header(), "Ответ."]])
    manager, _ = make(llm, monologue_min_interval_s=0)
    r1, r2, r3 = question_items()
    await say(manager, r1)
    manager.context.add(phrase("u_mic_1", YOU_1, 1.0, 10.3, "mic"))
    await say(manager, r2)
    manager.context.add(phrase("u_mic_2", YOU_2, 8.0, 3.6, "mic"))
    await say(manager, r3)
    await finish(manager)
    assert llm.auto_calls[-1][1].text == f"{Q1} {Q2} {Q3}"
    await manager.close()


@pytest.mark.asyncio
async def test_mic_overlapping_only_unrecognized_remote_speech_is_ignored():
    # 19.1.1: реплика Вы поверх речи remote, распознанной пустой (её нет в контексте),
    # не разрывает вопрос: интервал берётся из VAD remote (remote_speech).
    manager, _ = make(remote_speech=lambda: [(3_000_000, 9_000_000)])
    manager.context.add(phrase("u_remote_1", Q1, 0.0, 2.5))
    manager.context.add(phrase("u_mic_1", YOU_1, 4.0, 4.0, "mic"))
    manager.context.add(phrase("u_remote_2", Q2, 9.5, 3.0))
    reasons: list[str] = []
    assert texts(group_of(manager, reasons)) == [Q1, Q2]
    assert "перекрытие игнорировано" in reasons
    await manager.close()


@pytest.mark.asyncio
async def test_mic_overlapping_active_remote_speech_is_ignored():
    # 19.1.1: «активная речь VAD remote» — идущий сейчас интервал в remote_speech.
    manager, _ = make(remote_speech=lambda: [(5_000_000, 12_000_000)])
    manager.context.add(phrase("u_remote_1", Q1, 0.0, 4.0))
    manager.context.add(phrase("u_mic_1", YOU_2, 6.0, 4.0, "mic"))
    manager.context.add(phrase("u_remote_2", Q2, 12.5, 2.0))
    assert texts(group_of(manager)) == [Q1, Q2]
    await manager.close()


@pytest.mark.asyncio
async def test_mic_echo_of_remote_text_in_pause_keeps_one_group(caplog):
    # 19.1.2: mic в паузе (перекрытия нет), но его текст — повтор слов собеседника
    # (≥ 50 % слов в окне ±15 с) → эхо, вопрос продолжается; реплика остаётся в контексте.
    manager, _ = make()
    manager.context.add(phrase("u_remote_1", Q1, 0.0, 6.0))
    echo = phrase("u_mic_1", "решения Конституционного Суда влияют на толкование норм", 6.6, 1.8, "mic")
    manager.context.add(echo)
    manager.context.add(phrase("u_remote_2", Q2, 9.0, 3.0))
    assert overlap_us(echo.t_start, echo.t_end, [(0, 6_000_000), (9_000_000, 12_000_000)]) == 0
    reasons: list[str] = []
    assert texts(group_of(manager, reasons)) == [Q1, Q2]
    assert "эхо игнорировано" in reasons and "перекрытие игнорировано" not in reasons
    assert echo in manager.context.items
    await manager.close()


def test_is_echo_rules():
    # 19.1.2: порог 50 % по словам ≥ 3 букв, окно ±15 с, не менее двух таких слов.
    remote = phrase("u_remote_1", "Расскажите про индексы в базе данных", 20.0, 3.0)
    items = (remote,)
    near = lambda text, at=21.0: phrase("u_mic_1", text, at, 2.0, "mic")  # noqa: E731
    assert is_echo(near("индексы в базе данных"), items)
    # Ровно половина слов совпала: 2 из 4 → эхо; одно из трёх — нет.
    assert is_echo(near("индексы базе секунду подожди"), items)
    assert not is_echo(near("индексы сейчас скажу"), items)
    # Одно содержательное слово — не эхо, даже если оно совпало.
    assert not is_echo(near("да индексы"), items)
    # Слишком далеко по времени (> 15 с) — не эхо.
    assert not is_echo(near("индексы в базе данных", at=45.0), items)
    # Слова только «Вы» — не эхо; регистр, пунктуация и «ё» нормализуются.
    assert is_echo(near("ИНДЕКСЫ, в базе... данных!"), items)
    assert not is_echo(phrase("u_mic_1", "Секунду, сейчас скажу", 21.0, 2.0, "mic"), items)


@pytest.mark.asyncio
async def test_mic_in_pause_without_overlap_closes_question_as_before(caplog):
    # 19.1.3: «Секунду, сейчас скажу» в паузе собеседника — реальный ответ пользователя:
    # вопрос закрыт, новая группа начинается после неё (поведение 06b сохраняется).
    manager, _ = make()
    manager.context.add(phrase("u_remote_1", Q1, 0.0, 6.0))
    manager.context.add(phrase("u_mic_1", "Секунду, сейчас скажу", 6.6, 1.8, "mic"))
    manager.context.add(phrase("u_remote_2", Q2, 9.0, 3.0))
    reasons: list[str] = []
    assert texts(group_of(manager, reasons)) == [Q2]
    assert "значимая реплика Вы" in reasons
    with caplog.at_level(logging.INFO, logger="session_server.answer"):
        manager._log_group_reasons(reasons, manager._merge_group(group_of(manager)))
    assert "значимая реплика Вы" in "\n".join(record.getMessage() for record in caplog.records)
    await manager.close()


@pytest.mark.asyncio
@pytest.mark.parametrize(
    ("mic_start", "breaks"),
    [
        (5.7, True),   # заходит на речь remote на 0,3 с — в пределах допуска 0,5 с
        (5.5, True),   # ровно 0,5 с — допуск включительно
        (5.2, False),  # 0,8 с поверх речи — перекрытие
    ],
)
async def test_overlap_tolerance_is_half_a_second(mic_start, breaks):
    # 19.1.1: перекрытие не длиннее 0,5 с (реплика пользователя началась чуть раньше
    # конца фразы собеседника) вопрос закрывает, длиннее — нет.
    manager, _ = make()
    manager.context.add(phrase("u_remote_1", Q1, 0.0, 6.0))
    manager.context.add(phrase("u_mic_1", "Секунду, сейчас скажу", mic_start, 3.0, "mic"))
    manager.context.add(phrase("u_remote_2", Q2, 10.0, 3.0))
    group = group_of(manager)
    assert (texts(group) == [Q2]) is breaks
    await manager.close()


@pytest.mark.asyncio
async def test_insignificant_mic_never_matters():
    # Регрессия 06b: «угу» пользователя не значимая реплика и без перекрытия.
    manager, _ = make()
    manager.context.add(phrase("u_remote_1", Q1, 0.0, 6.0))
    manager.context.add(phrase("u_mic_1", "угу", 6.5, 0.5, "mic"))
    manager.context.add(phrase("u_remote_2", Q2, 9.0, 3.0))
    reasons: list[str] = []
    assert texts(group_of(manager, reasons)) == [Q1, Q2]
    assert reasons == []
    await manager.close()


def test_overlap_us_merges_intervals():
    # Перекрывающиеся интервалы remote не считаются дважды.
    assert overlap_us(0, 10, [(0, 6), (4, 8)]) == 8
    assert overlap_us(0, 10, [(12, 15)]) == 0
    assert overlap_us(5, 7, [(0, 10)]) == 2


@pytest.mark.asyncio
async def test_session_records_remote_speech_intervals_including_empty_asr():
    # 19.1.1: Session сохраняет интервалы всех финальных сегментов remote (даже если
    # ASR вернёт пустой текст) и не сохраняет сегменты mic; передаёт их в AnswerManager.
    async def send(message):
        pass

    asr = AsrService(FakeAsrClient(), health_interval_s=3600)
    session = Session(
        Settings(_env_file=None, session_token=SecretStr("offline")),
        asr, send, FakeVad, answer_client=FakeAutoLlm([]),
    )
    pcm = b"\0\0" * 1600
    await session.finalize_segment(
        session.channels["remote"], SpeechSegment(pcm, 1_000_000, 3_000_000)
    )
    await session.finalize_segment(
        session.channels["mic"], SpeechSegment(pcm, 5_000_000, 6_000_000)
    )
    assert session.answers.remote_speech() == [(1_000_000, 3_000_000)]
    await session.close()
    await asr.close()
    assert session.remote_speech_intervals() == []
