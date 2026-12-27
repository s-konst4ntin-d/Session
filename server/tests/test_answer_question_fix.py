"""Offline-проверки задачи 06b: целевой вопрос, ожидание финала и VAD remote."""

from __future__ import annotations

import asyncio
import json
import time

import httpx
import pytest
from pydantic import SecretStr

from session_server.answer import AnswerManager
from session_server.asr import AsrService
from session_server.context import FinalUtterance, SessionContext
from session_server.llm import KimiClient
from session_server.protocol import RequestAnswer
from session_server.session import Session
from session_server.settings import Settings
from session_server.vad import WINDOW_SAMPLES, ChannelVad

from tests.test_answer import FakeStream
from tests.test_session_server import FakeAsrClient, FakeVad


def item(
    identifier: str,
    source: str,
    text: str,
    start_s: int,
) -> FinalUtterance:
    return FinalUtterance(
        identifier, source, text, start_s * 1_000_000, start_s * 1_000_000 + 1_000_000
    )


def request(identifier: str, utterance_id: str | None = None) -> RequestAnswer:
    data = {
        "type": "request_answer",
        "session_id": "s_A",
        "request_id": identifier,
    }
    if utterance_id is not None:
        data["utterance_id"] = utterance_id
    return RequestAnswer.model_validate(data)


@pytest.mark.asyncio
async def test_transcript_is_one_user_message_and_remote_is_target_after_mic():
    # Задача 06b.1/.6: mic после вопроса — только контекст, не role=assistant.
    captured = {}

    def handler(http_request: httpx.Request) -> httpx.Response:
        captured.update(json.loads(http_request.content))
        return httpx.Response(
            200,
            text='data: {"choices":[{"delta":{"content":"Ответ."}}]}\n\ndata: [DONE]\n\n',
        )

    http = httpx.AsyncClient(transport=httpx.MockTransport(handler))
    client = KimiClient(
        Settings(ai_api_key=SecretStr("offline-test")), http_client=http
    )
    remote = item("u_remote_1", "remote", "Что такое индекс в базе данных?", 1)
    mic = item("u_mic_1", "mic", "так, секунду", 2)
    pieces = [piece async for piece in client.stream((remote, mic), remote)]
    assert pieces == ["Ответ."]
    messages = captured["messages"]
    assert len(messages) == 2
    assert [message["role"] for message in messages] == ["system", "user"]
    assert "role=assistant" not in json.dumps(messages, ensure_ascii=False)
    content = messages[1]["content"]
    assert "Вы: так, секунду" in content
    assert "Собеседник: Что такое индекс в базе данных?" in content
    assert content.index("Собеседник:") < content.index("Вы:")
    assert "Вопрос собеседника, на который нужно ответить: «Что такое индекс в базе данных?»" in content
    system = messages[0]["content"]
    assert "реплики «Вы» — только контекст" in system
    assert "не повторяй" in system and "не продолжай" in system
    await http.aclose()


@pytest.mark.asyncio
async def test_two_remote_finals_are_one_question_and_started_uses_last_id():
    # Задача 06b.2/.6: пауза VAD разбила вопрос — обе remote-части попадают в цель.
    context = SessionContext()
    context.add(item("u_remote_1", "remote", "Как работает", 1))
    context.add(item("u_remote_2", "remote", "индекс в базе данных?", 3))
    context.add(item("u_mic_1", "mic", "так", 4))
    stream = FakeStream([["Ответ."]])
    messages = []

    async def send(message: dict) -> None:
        messages.append(message)

    answers = AnswerManager("s_A", context, stream, send)
    await answers.handle(request("r_1"))
    await answers.active.task
    assert stream.calls[0][1].text == "Как работает индекс в базе данных?"
    assert messages[0]["type"] == "answer_started"
    assert messages[0]["utterance_id"] == "u_remote_2"
    await answers.close()


@pytest.mark.asyncio
async def test_new_group_without_id_supersedes_running_generation():
    # Ревью 06b.1: hotkey без ID во время генерации сравнивает новую группу.
    gate = asyncio.Event()
    stream = FakeStream([[gate], ["Ответ на новый вопрос."]])
    context = SessionContext()
    context.add(item("u_remote_1", "remote", "Первый вопрос?", 1))
    context.add(item("u_mic_1", "mic", "Я отвечу на первый вопрос", 2))
    messages = []

    async def send(message: dict) -> None:
        messages.append(message)

    answers = AnswerManager("s_A", context, stream, send)
    await answers.handle(request("r_old"))
    old_task = answers.active.task
    while stream.started == 0:
        await asyncio.sleep(0)
    context.add(item("u_remote_2", "remote", "Новый вопрос?", 3))
    await answers.handle(request("r_new"))
    new_task = answers.active.task
    await asyncio.gather(old_task, new_task, return_exceptions=True)
    cancelled = [message for message in messages if message["type"] == "answer_cancelled"]
    assert len(cancelled) == 1
    assert cancelled[0]["request_id"] == "r_old"
    assert cancelled[0]["reason"] == "superseded"
    assert stream.calls[-1][1].utterance_id == "u_remote_2"
    assert stream.calls[-1][1].text == "Новый вопрос?"
    assert messages[-1]["short"] == "Ответ на новый вопрос."
    assert not any(message.get("code") == "request_in_progress" for message in messages)
    await answers.close()


@pytest.mark.asyncio
async def test_same_group_without_id_still_deduplicates_running_generation():
    # Ревью 06b.1: request_in_progress допустим только для неизменной группы.
    gate = asyncio.Event()
    stream = FakeStream([[gate]])
    context = SessionContext()
    context.add(item("u_remote_1", "remote", "Тот же вопрос?", 1))
    messages = []

    async def send(message: dict) -> None:
        messages.append(message)

    answers = AnswerManager("s_A", context, stream, send)
    await answers.handle(request("r_old"))
    task = answers.active.task
    while stream.started == 0:
        await asyncio.sleep(0)
    await answers.handle(request("r_new"))
    assert messages[-1]["code"] == "request_in_progress"
    assert stream.started == 1
    gate.set()
    await task
    await answers.close()


@pytest.mark.asyncio
async def test_short_mic_does_not_split_group_but_meaningful_mic_does():
    # Задача 06b.2: реплики до двух слов и поддакивания не разрывают вопрос.
    context = SessionContext()
    for value in (
        item("u_remote_1", "remote", "Первая часть вопроса", 1),
        item("u_mic_1", "mic", "угу", 2),
        item("u_remote_2", "remote", "вторая часть вопроса", 3),
        item("u_mic_2", "mic", "сейчас посмотрю документацию", 4),
        item("u_remote_3", "remote", "Новый отдельный вопрос?", 5),
    ):
        context.add(value)
    stream = FakeStream([["Ответ."]])
    messages = []

    async def send(message: dict) -> None:
        messages.append(message)

    answers = AnswerManager("s_A", context, stream, send)
    target = answers._find_utterance(request("r_1"))
    assert target is not None and target.text == "Новый отдельный вопрос?"
    await answers.close()


def make_waiting_session(
    stream: FakeStream,
    *,
    wait_final_s: float = 2.0,
) -> tuple[Session, list[dict], FakeAsrClient]:
    messages = []

    async def send(message: dict) -> None:
        messages.append(message)

    asr_client = FakeAsrClient()
    service = AsrService(asr_client, health_interval_s=3600)
    service.status = "ready"
    session = Session(
        Settings(
            session_token=SecretStr("offline"),
            frame_ms=40,
            vad_preroll_ms=0,
            vad_padding_ms=0,
            answer_wait_final_s=wait_final_s,
            asr_partial_interval_s=1.5,
        ),
        service,
        send,
        FakeVad,
        answer_client=stream,
    )
    session.state = "active"
    return session, messages, asr_client


@pytest.mark.asyncio
async def test_group_is_bounded_by_chars_keeps_old_part_and_falls_back_after_meaningful_mic():
    # Задача 06b.2/18: ограничение N символов, без возрастного предела 45 с; fallback последней remote-группы.
    stream = FakeStream()
    messages = []

    async def send(message: dict) -> None:
        messages.append(message)

    context = SessionContext()
    context.add(item("u_remote_old", "remote", "Старая часть", 1))
    context.add(item("u_remote_recent", "remote", "Недавний вопрос", 50))
    context.add(item("u_mic_context", "mic", "угу", 52))
    answers = AnswerManager("s_A", context, stream, send)
    # Задача 18: возрастного отбрасывания начала (прежние 45 с) больше нет —
    # длинный вопрос не обрезается, реплики остаются одной группой.
    target = answers._find_utterance(request("r_1"))
    assert target is not None and target.text == "Старая часть Недавний вопрос"

    context = SessionContext()
    context.add(item("u_remote_first", "remote", "а" * 80, 1))
    context.add(item("u_remote_last", "remote", "б" * 80, 2))
    limited = AnswerManager("s_A", context, stream, send, question_max_chars=100)
    target = limited._find_utterance(request("r_2"))
    assert target is not None and target.text == "б" * 80

    context = SessionContext()
    context.add(item("u_remote_before", "remote", "Вопрос до ответа пользователя?", 1))
    context.add(item("u_mic_answer", "mic", "Я уже проверил конфигурацию", 2))
    fallback = AnswerManager("s_A", context, stream, send)
    target = fallback._find_utterance(request("r_3"))
    assert target is not None and target.text == "Вопрос до ответа пользователя?"
    await answers.close()
    await limited.close()
    await fallback.close()


@pytest.mark.asyncio
async def test_request_during_remote_speech_waits_for_asr_and_full_question():
    # Задача 06b.3/.6: генерация начинается после распознанного финала, не по черновику.
    stream = FakeStream([["Ответ."]])
    session, messages, asr_client = make_waiting_session(stream)
    # Первый вопрос сессии: started ждёт первый валидный финал, фиктивного ID нет.
    remote = session.channels["remote"]
    remote.vad.model = FakeVad([0.9] * 6 + [0.0] * 48)
    from session_server.protocol import pack_audio_frame

    for seq in range(6):
        await session.handle_audio(
            pack_audio_frame("remote", seq, seq * 40_000, b"\x01\x00" * 640)
        )
    await session.answers.handle(request("r_1"))
    task = session.answers.active.task
    await asyncio.sleep(0.02)
    assert not task.done(), [message for message in messages if message["type"] == "error"]
    assert stream.started == 0
    assert not [message for message in messages if message["type"].startswith("answer_")]
    for seq in range(6, 46):
        await session.handle_audio(
            pack_audio_frame("remote", seq, seq * 40_000, b"\x00\x00" * 640)
        )
    await asyncio.wait_for(session.scheduler.drain(), timeout=1)
    assert any(
        message["type"] == "transcript_final" for message in messages
    ), [message["type"] for message in messages]
    await asyncio.wait_for(task, timeout=1)
    assert asr_client.calls
    assert stream.calls[0][1].text == "синтетическая реплика"
    started = next(message for message in messages if message["type"] == "answer_started")
    assert started["utterance_id"] == stream.calls[0][1].utterance_id
    assert stream.calls[0][1].t_end == 192_000
    assert messages[-1]["type"] == "answer_done"
    await session.asr.close()
    await session.close()


@pytest.mark.asyncio
async def test_slow_transcript_send_cannot_release_wait_before_context_add():
    # Ревью 06b круг 3: send уступает управление, но группа ждёт context.add.
    stream = FakeStream([["Ответ."]])
    messages = []
    final_send_started = asyncio.Event()

    async def send(message: dict) -> None:
        if message["type"] == "transcript_final":
            final_send_started.set()
            await asyncio.sleep(0.01)
        messages.append(message)

    class TwoPartAsr(FakeAsrClient):
        def __init__(self) -> None:
            super().__init__()
            self.texts = iter(("Первая часть вопроса", "вторая часть вопроса"))

        async def transcribe(self, wav: bytes) -> str:
            self.calls.append(wav)
            return next(self.texts)

    asr_client = TwoPartAsr()
    service = AsrService(asr_client, health_interval_s=3600)
    service.status = "ready"
    session = Session(
        Settings(
            session_token=SecretStr("offline"),
            answer_wait_final_s=2,
            vad_preroll_ms=0,
            vad_padding_ms=0,
        ),
        service,
        send,
        FakeVad,
        answer_client=stream,
    )
    session.state = "active"
    from session_server.scheduler import FINAL_REMOTE, AsrJob

    first = AsrJob(
        FINAL_REMOTE, "u_remote_first", "remote", "final", b"\x01\x00" * 320,
        0, 1_000_000, time.monotonic(),
    )
    second = AsrJob(
        FINAL_REMOTE, "u_remote_second", "remote", "final", b"\x01\x00" * 320,
        1_000_000, 2_000_000, time.monotonic(),
    )
    assert session._submit_final(first)
    assert session._submit_final(second)
    await session.answers.handle(request("r_1"))
    task = session.answers.active.task
    await asyncio.wait_for(final_send_started.wait(), timeout=0.5)
    assert stream.started == 0
    assert session.remote_needs_wait()
    await asyncio.wait_for(task, timeout=1)
    assert stream.calls[0][1].text == "Первая часть вопроса вторая часть вопроса"
    assert stream.calls[0][1].utterance_id == "u_remote_second"
    await session.asr.close()
    await session.close()


@pytest.mark.asyncio
async def test_new_request_cancels_wait_before_new_response():
    # Задача 06b.3/.6: тайм-аут отвечает по имеющемуся; новый hotkey отменяет ожидание.
    stream = FakeStream([["Первый ответ."], ["Второй ответ."]])
    session, messages, _ = make_waiting_session(stream, wait_final_s=2.0)
    session.context.add(item("u_remote_1", "remote", "Уже распознанный вопрос?", 1))
    remote = session.channels["remote"]
    remote.vad._start_us = 2_000_000
    waiting = asyncio.Event()
    wait_calls = 0

    async def controlled_wait() -> None:
        nonlocal wait_calls
        wait_calls += 1
        if wait_calls == 1:
            waiting.set()
            await asyncio.sleep(10)

    session.answers.wait_remote_final = controlled_wait
    await session.answers.handle(request("r_old"))
    old_task = session.answers.active.task
    await asyncio.wait_for(waiting.wait(), timeout=0.5)
    session.answers.remote_needs_wait = lambda: False
    remote.vad._start_us = None
    session.context.add(item("u_remote_2", "remote", "Новый полный вопрос?", 2))
    await session.answers.handle(request("r_new"))
    new_task = session.answers.active.task
    await asyncio.gather(old_task, new_task, return_exceptions=True)
    assert old_task.cancelled()
    cancelled = next(message for message in messages if message["type"] == "answer_cancelled")
    assert cancelled["request_id"] == "r_old" and cancelled["reason"] == "superseded"
    assert stream.started == 1
    assert stream.calls[0][1].utterance_id == "u_remote_2"
    assert messages[-1]["short"] == "Первый ответ."
    await session.asr.close()
    await session.close()


@pytest.mark.asyncio
async def test_wait_timeout_uses_available_final():
    # Задача 06b.3: по истечении answer_wait_final_s используется прежний финал.
    stream = FakeStream([["Ответ по имеющемуся."]])
    session, messages, _ = make_waiting_session(stream, wait_final_s=0.03)
    session.context.add(item("u_remote_1", "remote", "Прежний вопрос?", 1))
    session.channels["remote"].vad._start_us = 2_000_000
    await session.answers.handle(request("r_1"))
    await asyncio.wait_for(session.answers.active.task, timeout=1)
    assert stream.started == 1
    assert stream.calls[0][1].text == "Прежний вопрос?"
    assert messages[-1]["type"] == "answer_done"
    await session.asr.close()
    await session.close()


def pcm_window(marker: int) -> bytes:
    samples = [0] * WINDOW_SAMPLES
    samples[0] = marker
    return b"".join(value.to_bytes(2, "little", signed=True) for value in samples)


def feed_vad(vad: ChannelVad, probabilities: list[float]) -> list:
    emitted = []
    for index, probability in enumerate(probabilities):
        emitted.extend(
            vad.process(pcm_window(index), index * 32_000, probability=probability)
        )
    return emitted


@pytest.mark.asyncio
async def test_remote_pause_900_does_not_finalize_1100_does_mic_700_does():
    # Задача 06b.4/.6: 0,9 с внутри вопроса не режет remote; 1,1 с и mic 0,7 с режут.
    speech = [0.9] * 4
    assert feed_vad(ChannelVad(FakeVad(), pause_ms=1000), speech + [0.0] * 28) == []
    remote = feed_vad(ChannelVad(FakeVad(), pause_ms=1000), speech + [0.0] * 35)
    mic = feed_vad(ChannelVad(FakeVad(), pause_ms=700), speech + [0.0] * 22)
    assert len(remote) == 1 and len(mic) == 1


@pytest.mark.asyncio
async def test_preroll_200ms_precedes_vad_threshold_in_final_pcm():
    # Задача 06b.4/.6: 192 мс окна до порога + начало порогового окна в PCM.
    vad = ChannelVad(
        FakeVad(), pause_ms=700, min_speech_ms=32, preroll_ms=200, padding_ms=150
    )
    for index in range(6):
        capture_us = 200_000 + index * 32_000
        assert vad.process(pcm_window(index + 1), capture_us, probability=0.0) == []
    segments = []
    for index in range(6, 10):
        capture_us = 200_000 + index * 32_000
        segments.extend(
            vad.process(pcm_window(index + 1), capture_us, probability=0.9)
        )
    for index in range(10, 32):
        capture_us = 200_000 + index * 32_000
        segments.extend(
            vad.process(pcm_window(index + 1), capture_us, probability=0.0)
        )
    assert len(segments) == 1
    segment = segments[0]
    samples = [
        int.from_bytes(segment.pcm[offset : offset + 2], "little", signed=True)
        for offset in range(0, len(segment.pcm), 2)
    ]
    first_marker = next(value for value in samples if value)
    assert first_marker == 1
    assert segment.pcm.index((6).to_bytes(2, "little", signed=True)) == 5 * WINDOW_SAMPLES * 2
    assert segment.t_start == 392_000
    assert segment.t_end == 200_000 + 10 * 32_000
    assert len(segment.pcm) >= (192 + 128) * 32
    # Окно 32 мс: после речи доступны четыре окна padding (128 мс из ~150 мс).
    assert segment.t_end == 200_000 + 10 * 32_000
    speech_samples = (segment.t_end - segment.t_start) * 16 // 1000
    assert len(segment.pcm) // 2 - speech_samples >= 192 + 128


@pytest.mark.asyncio
async def test_short_final_is_kept_and_trailing_silence_does_not_start_speech():
    # Задача 06b.4: min speech считается по речи, а не по pre-roll; тишина не речь.
    vad = ChannelVad(
        FakeVad(), pause_ms=700, min_speech_ms=100, preroll_ms=200, padding_ms=150
    )
    probabilities = [0.0] * 6 + [0.9] * 4 + [0.0] * 22 + [0.9] * 4 + [0.0] * 22
    emitted = feed_vad(vad, probabilities)
    assert len(emitted) == 2
    assert emitted[0].t_end - emitted[0].t_start == 128_000
    assert emitted[1].t_start > emitted[0].t_end


@pytest.mark.asyncio
async def test_padding_applies_to_second_phrase_and_min_speech_ignores_buffers():
    # Ревью 06b.2/.3: padding не обнуляется; 32 мс < min=100 мс даже с буферами.
    vad = ChannelVad(
        FakeVad(), pause_ms=700, min_speech_ms=100, preroll_ms=200, padding_ms=150
    )
    probabilities = [0.0] * 6 + [0.9] + [0.0] * 22
    assert feed_vad(vad, probabilities) == []

    vad = ChannelVad(
        FakeVad(), pause_ms=700, min_speech_ms=100, preroll_ms=200, padding_ms=150
    )
    probabilities = [0.0] * 6 + [0.9] * 4 + [0.0] * 22 + [0.9] * 4 + [0.0] * 22
    emitted = feed_vad(vad, probabilities)
    assert len(emitted) == 2
    for index, segment in enumerate(emitted):
        speech_samples = (segment.t_end - segment.t_start) * 16 // 1000
        pcm_samples = len(segment.pcm) // 2
        assert speech_samples == 2048
        # Padding присутствует в PCM после последнего речевого окна и не
        # обнуляется после _emit первой фразы; pre-roll проверяется отдельно.
        assert pcm_samples >= 2400
        if index == 1:
            assert pcm_samples == 4448



@pytest.mark.asyncio
async def test_empty_asr_final_releases_wait_without_context():
    # Ревью 06b: пустой ASR — обработанный финал, ожидание не зависает до timeout.
    class EmptyAsr(FakeAsrClient):
        async def transcribe(self, wav: bytes) -> str:
            self.calls.append(wav)
            return ""

    stream = FakeStream()
    session, messages, asr_client = make_waiting_session(stream)
    empty = EmptyAsr()
    session.asr.client = empty
    from session_server.scheduler import FINAL_REMOTE, AsrJob

    job = AsrJob(FINAL_REMOTE, "u_remote_empty", "remote", "final", b"\x01\x00" * 320, 0, 20_000, time.monotonic())
    session._inflight.add(job.utterance_id)
    session._completed_finals[job.utterance_id] = asyncio.Event()
    await session._execute_job(job)
    assert empty.calls
    await asyncio.wait_for(session.wait_remote_final(), timeout=0.5)
    assert job.utterance_id in session._finalized_ids
    assert not any(item.source == "remote" for item in session.context.items)
    await session.asr.close()
    await session.close()


@pytest.mark.asyncio
async def test_discarded_short_segment_releases_wait_without_asr_job():
    # Ревью 06b: короткий VAD-сегмент будит ожидание и не создаёт ASR-запрос.
    stream = FakeStream()
    session, messages, asr_client = make_waiting_session(stream)
    channel = session.channels["remote"]
    channel.vad._start_us = 1
    waiting = asyncio.create_task(session.wait_remote_final())
    await asyncio.sleep(0)
    assert not waiting.done()
    from session_server.vad import SpeechSegment

    await session.finalize_segment(channel, SpeechSegment(b"", 0, 0))
    channel.vad._start_us = None  # VAD уже сброшен после отброшенного сегмента.
    await asyncio.wait_for(waiting, timeout=0.2)
    assert asr_client.calls == []
    await session.asr.close()
    await session.close()


@pytest.mark.asyncio
async def test_session_uses_distinct_default_pauses():
    # Задача 06b.4: значения по умолчанию подключены к каналам Session, не только к VAD.
    session, _, _ = make_waiting_session(FakeStream())
    assert session.channels["remote"].vad.pause_samples == 16_000
    assert session.channels["mic"].vad.pause_samples == 11_200
    await session.asr.close()
    await session.close()
