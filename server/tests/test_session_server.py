"""Offline-проверки задачи 05; сеть GigaAM заменена фейком."""

from __future__ import annotations

import asyncio
import time
from pathlib import Path

import numpy as np
import pytest
from fastapi.testclient import TestClient
from pydantic import SecretStr
from starlette.testclient import WebSocketDenialResponse

from session_server.app import create_app
from session_server.asr import AsrError, AsrService
from session_server.audio import AudioRingBuffer, PendingPcm, pcm_to_wav
from session_server.context import FinalUtterance, SessionContext
from session_server.protocol import Pause, Ping, Stop, pack_audio_frame
from session_server.scheduler import FINAL_MIC, FINAL_REMOTE, PARTIAL_REMOTE, AsrJob, AsrScheduler
from session_server.session import SequenceTracker, Session
from session_server.settings import Settings
from session_server.vad import ChannelVad, SileroOnnx, WINDOW_SAMPLES

TOKEN = "test-session-token"  # Не секрет: константа локальной тестовой фикстуры.
AUTH = {"Authorization": f"Bearer {TOKEN}"}
PCM20 = b"\x01\x00" * 320


class FakeAsrClient:
    def __init__(self, failures: int = 0) -> None:
        self.failures = failures
        self.calls: list[bytes] = []
        self.health_calls = 0
        self.closed = False

    async def transcribe(self, wav: bytes) -> str:
        self.calls.append(wav)
        if self.failures:
            self.failures -= 1
            raise AsrError("синтетический сбой")
        return "синтетическая реплика"

    async def health(self) -> bool:
        self.health_calls += 1
        return True

    async def close(self) -> None:
        self.closed = True


class FakeVad:
    """Детерминированная последовательность вероятностей на окнах 32 мс."""

    def __init__(self, probabilities=()) -> None:
        self.probabilities = iter(probabilities)
        self.last = 0.0

    def probability(self, pcm: bytes) -> float:
        self.last = next(self.probabilities, self.last)
        return self.last

    def reset(self) -> None:
        pass


def settings(**kwargs) -> Settings:
    return Settings(
        session_token=SecretStr(TOKEN),
        asr_partial_interval_s=1.0,
        **kwargs,
    )


def make_session(
    monkeypatch=None,
    *,
    probabilities=(),
    vad_pause_ms=700,
    max_utterance_s=12.0,
    asr_client=None,
) -> tuple[Session, list[dict], object]:
    messages: list[dict] = []

    async def send(message: dict) -> None:
        messages.append(message)

    client = asr_client or FakeAsrClient()
    service = AsrService(client, health_interval_s=3600)
    service.status = "ready"
    session = Session(
        settings(
            vad_pause_ms=vad_pause_ms,
            max_utterance_s=max_utterance_s,
            frame_ms=40,
        ),
        service,
        send,
        lambda: FakeVad(probabilities),
    )
    return session, messages, client


def frame(source: str, seq: int, time_us: int | None = None, pcm: bytes = PCM20) -> bytes:
    return pack_audio_frame(source, seq, seq * 20_000 if time_us is None else time_us, pcm)


async def close_session(session: Session) -> None:
    await session.asr.close()
    await session.close()


def test_authorization_is_required_before_websocket_upgrade():
    # Задача 05.2 / протокол §1.1: HTTP 401, Bearer, без токена в hello/query.
    app = create_app(settings(), asr_service=AsrService(FakeAsrClient()), model_factory=FakeVad)
    with TestClient(app) as client:
        with pytest.raises(WebSocketDenialResponse) as missing:
            with client.websocket_connect("/ws"):
                pass
        assert missing.value.status_code == 401
        with pytest.raises(WebSocketDenialResponse) as wrong:
            with client.websocket_connect("/ws", headers={"Authorization": "Bearer wrong"}):
                pass
        assert wrong.value.status_code == 401
        with client.websocket_connect("/ws", headers=AUTH) as ws:
            ws.send_json({"type": "hello", "version": 1, "client": "test"})
            ack = ws.receive_json()
            assert ack["type"] == "hello_ack"
            assert ack["features"] == ["request_answer", "set_outputs", "auto_answer", "search"]
            assert ack["vad_pause_ms"] == 700
            assert ack["max_audio_buffer_s"] == 30
            ws.send_json({"type": "stop", "session_id": ack["session_id"]})
    health_app = create_app(
        Settings(), asr_service=AsrService(FakeAsrClient()), model_factory=FakeVad
    )
    with TestClient(health_app) as health_client:
        response = health_client.get("/healthz")
    assert response.status_code == 200


def test_hello_and_audio_messages_over_websocket():
    # Задача 05.1/9: /ws принимает start, кадр с ошибкой не обрабатывается.
    app = create_app(settings(), asr_service=AsrService(FakeAsrClient()), model_factory=FakeVad)
    with TestClient(app) as client:
        with client.websocket_connect("/ws", headers=AUTH) as ws:
            ws.send_json({"type": "hello", "version": 1, "client": "test"})
            ack = ws.receive_json()
            assert ws.receive_json()["type"] == "asr_status"
            ws.send_json({"type": "start", "session_id": ack["session_id"]})
            ws.send_bytes(b"short")
            error = ws.receive_json()
            assert error["code"] == "audio_format"
            ws.send_json({"type": "ping", "ping_id": "p_1"})
            assert ws.receive_json()["type"] == "pong"
            ws.send_json({"type": "stop", "session_id": ack["session_id"]})


def test_sequence_gap_duplicate_and_independent_ack():
    # Протокол §2.2: пропуск не заполняется нулями; повтор не обрабатывается.
    tracker = SequenceTracker()
    accepted, missing = tracker.accept(unpack(frame("remote", 0)))
    assert accepted and missing == 0
    accepted, missing = tracker.accept(unpack(frame("remote", 3)))
    assert accepted and missing == 2
    accepted, _ = tracker.accept(unpack(frame("remote", 3)))
    assert not accepted
    assert tracker.gaps == 2 and tracker.duplicates == 1
    assert tracker.ack().model_dump(exclude_none=True) == {"remote": 0}
    tracker.accept(unpack(frame("mic", 0)))
    assert tracker.ack().model_dump(exclude_none=True) == {"mic": 0, "remote": 0}


def test_ack_does_not_jump_first_or_later_gap():
    # Ревью 05: ACK подтверждает только непрерывную последовательность от seq=0.
    tracker = SequenceTracker()
    accepted, missing = tracker.accept(unpack(frame("remote", 4)))
    assert accepted and missing == 4
    assert tracker.ack() is None
    tracker.accept(unpack(frame("remote", 5)))
    assert tracker.ack() is None
    tracker.accept(unpack(frame("remote", 0)))
    # Поздний seq=0 отбрасывается как старый, а не «чинит» потерю задним числом.
    assert tracker.ack() is None


def unpack(raw: bytes):
    from session_server.protocol import unpack_audio_frame

    return unpack_audio_frame(raw)


@pytest.mark.asyncio
async def test_audio_gap_sends_error_and_session_continues():
    # Задача 05.9: фактический разбор кадров и уведомление audio_gap.
    session, messages, _ = make_session()
    session.settings.frame_ms = 20
    session.state = "active"
    await session.handle_audio(frame("remote", 0, pcm=PCM20))
    await session.handle_audio(frame("remote", 2, pcm=PCM20))
    await session.handle_audio(frame("remote", 2, pcm=PCM20))
    errors = [m for m in messages if m["type"] == "error"]
    assert len(errors) == 1 and errors[0]["code"] == "audio_gap"
    assert session.sequences.last["remote"] == 2
    assert session.sequences.ack().model_dump(exclude_none=True) == {"remote": 0}
    await close_session(session)


@pytest.mark.asyncio
async def test_scheduler_priorities_and_partial_skip():
    # PLAN «Очередь»: финал remote > черновик > финал mic; занятые слоты пропускают draft.
    release = asyncio.Event()
    started: list[str] = []

    async def handler(job: AsrJob) -> None:
        started.append(job.utterance_id)
        await release.wait()

    queue = AsrScheduler(handler, slots=2, queue_limit=4)
    queue.start()

    def job(kind: str, name: str, priority: int) -> AsrJob:
        return AsrJob(priority, name, "remote", kind, b"\0\0" * 512, 0, 32_000, time.monotonic())

    # Два активных слота; draft отклоняется и не попадает в heap.
    assert queue.submit(job("final", "mic_busy", FINAL_MIC))
    assert queue.submit(job("final", "remote_busy", FINAL_REMOTE))
    await asyncio.sleep(0.02)
    assert not queue.submit(job("partial", "skipped", PARTIAL_REMOTE))
    assert queue.dropped_partials == 1
    # Черновик при свободном слоте запускается до низкоприоритетного mic.
    release.set()
    await asyncio.sleep(0.02)
    release.clear()
    assert queue.pending == 0 and queue.busy == 0

    async def immediate(job: AsrJob) -> None:
        started.append(job.utterance_id)

    order_started: list[str] = []
    order_release = asyncio.Event()

    async def ordered_handler(job: AsrJob) -> None:
        order_started.append(job.utterance_id)
        if job.utterance_id == "busy":
            await order_release.wait()

    order_queue = AsrScheduler(ordered_handler, slots=1, queue_limit=4)
    order_queue.start()
    order_queue.submit(job("final", "busy", FINAL_REMOTE))
    await asyncio.sleep(0.02)
    order_queue.submit(job("final", "mic", FINAL_MIC))
    assert not order_queue.submit(job("partial", "draft_skip", PARTIAL_REMOTE))
    order_queue.submit(job("final", "remote", FINAL_REMOTE))
    assert order_queue._heap[0].utterance_id == "remote"
    order_release.set()
    await asyncio.sleep(0.03)
    assert order_started == ["busy", "remote", "mic"]
    # При свободном слоте новый черновик действительно принимается и запускается.
    order_queue.submit(job("partial", "draft", PARTIAL_REMOTE))
    await asyncio.sleep(0.02)
    assert order_started[-1] == "draft"
    await queue.close(discard=True)
    await order_queue.close(discard=True)
    assert set(started[:2]) == {"remote_busy", "mic_busy"}


@pytest.mark.asyncio
async def test_scheduler_queue_limit_rejects_final():
    # Задача 05.6: число ожидающих заданий ограничено настройкой; переполнение видимо.
    gate = asyncio.Event()

    async def handler(job: AsrJob) -> None:
        await gate.wait()

    queue = AsrScheduler(handler, slots=1, queue_limit=1)
    queue.start()
    queue.submit(
        AsrJob(FINAL_REMOTE, "u_busy", "remote", "final", b"\0\0" * 512, 0, 32_000, time.monotonic())
    )
    await asyncio.sleep(0.02)
    queue.submit(
        AsrJob(FINAL_REMOTE, "u_wait", "remote", "final", b"\0\0" * 512, 0, 32_000, time.monotonic())
    )
    await asyncio.sleep(0.02)
    assert queue.pending == 1 and queue.busy == 1
    assert not queue.submit(
        AsrJob(FINAL_REMOTE, "u_overflow", "remote", "final", b"\0\0" * 512, 0, 32_000, time.monotonic())
    )
    assert queue.rejected_jobs == 1
    gate.set()
    await asyncio.sleep(0.02)
    await queue.close()


@pytest.mark.asyncio
async def test_scheduler_resume_processes_jobs_after_drain():
    # Протокол §1.2: pause ждёт финалы; resume продолжает ту же сессию и очередь.
    handled: list[str] = []

    async def handler(job: AsrJob) -> None:
        handled.append(job.utterance_id)

    queue = AsrScheduler(handler, slots=2, queue_limit=2)
    queue.start()
    await queue.drain()
    assert all(not task.done() for task in queue._workers)
    queue.resume()
    queue.submit(
        AsrJob(FINAL_REMOTE, "u_remote_after_resume", "remote", "final", b"\0\0" * 512, 0, 32_000, time.monotonic())
    )
    await asyncio.sleep(0.03)
    assert handled == ["u_remote_after_resume"]
    await queue.close(discard=True)


@pytest.mark.asyncio
async def test_final_after_configured_silence_excludes_pause():
    # PLAN: финал после 700 мс; t_end — конец речи, не конец паузы.
    vad = ChannelVad(
        FakeVad(), pause_ms=700, min_speech_ms=32, preroll_ms=0, padding_ms=0
    )
    pcm = b"\0\0" * WINDOW_SAMPLES
    emitted = []
    for index in range(10):
        emitted.extend(vad.process(pcm, index * 32_000, probability=0.9))
    assert not emitted
    for index in range(10, 32):
        emitted.extend(vad.process(pcm, index * 32_000, probability=0.0))
    assert len(emitted) == 1
    segment = emitted[0]
    assert segment.t_start == 0
    assert segment.t_end == 320_000
    assert len(segment.pcm) == 320 * 32
    assert not segment.forced


def test_long_utterance_splits_with_overlap():
    # Отчёт 01: ориентир 12 с; без паузы принудительный разрез с перекрытием.
    vad = ChannelVad(FakeVad(), max_utterance_s=0.64, overlap_ms=100, min_speech_ms=32)
    pcm = b"\x01\x00" * WINDOW_SAMPLES
    emitted = []
    for index in range(20):
        emitted.extend(vad.process(pcm, index * 32_000, probability=0.9))
    assert len(emitted) == 1
    assert emitted[0].forced
    assert 0.64 - 0.001 <= len(emitted[0].pcm) / 32_000 <= 0.64
    assert vad.active
    assert len(vad.pcm) == 1600 * 2  # Ровно 100 мс перекрытия.
    assert vad.t_start < emitted[0].t_end


def test_long_utterance_prefers_vad_pause():
    # Задача 05.5: вместо жёсткого разреза используется последняя пауза >=100 мс.
    vad = ChannelVad(FakeVad(), max_utterance_s=0.64, split_pause_ms=96, min_speech_ms=32)
    pcm = b"\0\0" * WINDOW_SAMPLES
    emitted = []
    for index in range(20):
        probability = 0.0 if 7 <= index < 11 else 0.9
        emitted.extend(vad.process(pcm, index * 32_000, probability=probability))
    assert len(emitted) == 1
    assert emitted[0].t_end == 7 * 32_000
    assert emitted[0].forced
    assert vad.active


@pytest.mark.asyncio
async def test_asr_retry_then_error_and_audio_stays_in_bounded_memory():
    # Задача 05.4/6/9: ровно один повтор, error после него, recent остаётся ограниченным.
    client = FakeAsrClient(failures=2)
    session, messages, _ = make_session(asr_client=client)
    session.state = "active"
    for seq in range(6):
        await session.handle_audio(frame("remote", seq, time_us=seq * 40_000, pcm=b"\x01\x00" * 640))
    # Вероятность по умолчанию 0: речи нет, но входной recent сохраняет последние кадры.
    assert client.calls == []
    assert len(session.channels["remote"].recent) == 40 * 32 * 6
    job = AsrJob(FINAL_REMOTE, "u_remote_1", "remote", "final", b"\0\0" * 320, 0, 20_000, time.monotonic())
    await session._execute_job(job)
    assert len(client.calls) == 2
    errors = [m for m in messages if m["type"] == "error"]
    assert errors[-1]["code"] == "asr_unavailable" and errors[-1]["retryable"]
    await close_session(session)


@pytest.mark.asyncio
async def test_session_final_context_and_cleanup():
    # Задача 05.7/9: mic даёт только финал; stop/close удаляет контекст и PCM.
    session, messages, client = make_session(
        probabilities=tuple(0.9 if index < 10 else 0.0 for index in range(26))
    )
    session.state = "active"
    # 320 мс речи + 704 мс тишины: каждый кадр 40 мс.
    for seq in range(26):
        pcm = b"\x01\x00" * 640 if seq < 8 else b"\0\0" * 640
        await session.handle_audio(frame("mic", seq, time_us=seq * 40_000, pcm=pcm))
    await session.scheduler.drain()
    finals = [m for m in messages if m["type"] == "transcript_final"]
    assert len(finals) == 1
    assert finals[0]["t_start"] == 0 and finals[0]["t_end"] == 320_000
    assert not [m for m in messages if m["type"] == "transcript_partial"]
    assert len(client.calls) == 1
    assert len(session.context) == 1
    await session.close()
    assert len(session.context) == 0
    assert len(session.channels["mic"].recent) == 0
    assert len(session.channels["mic"].pending) == 0
    assert session.scheduler.pending == 0
    await session.asr.close()


def test_bounded_buffers_and_context_window():
    # Задача 05.6/7: 30 с recent, короткий pending и ~3–4 тыс. токенов контекста.
    ring = AudioRingBuffer(1)
    for index in range(50):
        ring.append(PCM20, index * 20_000)
    assert len(ring) == 32_000
    pending = PendingPcm(1024)
    pending.append(PCM20, 0)
    with pytest.raises(OverflowError):
        pending.append(PCM20, 20_000)
    context = SessionContext(max_chars=1000)
    for index in range(20):
        context.add(FinalUtterance(f"u_remote_{index}", "remote", "я" * 100))
    assert context.size <= 1000
    assert len(context) < 20
    context.clear()
    assert context.size == 0 and not context.items


def test_wav_is_pcm16_mono_16khz():
    # Задача 05.4: форма POST содержит корректный WAV полностью в памяти.
    import io
    import wave

    wav = pcm_to_wav(PCM20)
    with wave.open(io.BytesIO(wav), "rb") as stream:
        assert (stream.getnchannels(), stream.getsampwidth(), stream.getframerate()) == (1, 2, 16_000)
        assert stream.getnframes() == 320


@pytest.mark.asyncio
async def test_health_loop_emits_status_only_on_change():
    # Задача 05.4: периодический /health и дедупликация asr_status.
    client = FakeAsrClient()
    service = AsrService(client, health_interval_s=0.01)
    states: list[str] = []

    async def listener(status: str) -> None:
        states.append(status)

    service.subscribe(listener)
    await service._set_status("starting")
    task = asyncio.create_task(service._health_loop())
    await asyncio.sleep(0.035)
    task.cancel()
    await asyncio.gather(task, return_exceptions=True)
    assert client.health_calls >= 2
    assert states.count("ready") == 1


def test_real_silero_onnx_runs_on_synthetic_audio():
    # Задача 05.3: реальный ONNX Runtime, два независимых канала, без torch и сети.
    path = Path(__file__).parents[1] / "session_server" / "models" / "silero_vad.onnx"
    first = SileroOnnx(path)
    second = SileroOnnx(path)
    silence = np.zeros(WINDOW_SAMPLES, dtype="<i2").tobytes()
    tone = (np.sin(np.arange(WINDOW_SAMPLES) * 0.1) * 5000).astype("<i2").tobytes()
    first_silence = first.probability(silence)
    second_tone = second.probability(tone)
    assert 0.0 <= first_silence <= 1.0
    assert 0.0 <= second_tone <= 1.0
    assert first_silence < 0.5
