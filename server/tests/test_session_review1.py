"""Регрессионные offline-тесты первого круга ревью задачи 05."""

from __future__ import annotations

import asyncio
import json
import time

import pytest
from fastapi.testclient import TestClient
from pydantic import SecretStr
from starlette.websockets import WebSocketDisconnect

from session_server.app import create_app
from session_server.asr import AsrError, AsrService
from session_server.scheduler import FINAL_REMOTE, PARTIAL_REMOTE, AsrJob
from session_server.session import Session
from session_server.settings import Settings
from session_server.vad import SpeechSegment

from tests.test_session_server import FakeAsrClient, FakeVad, close_session


class ControlledAsr(FakeAsrClient):
    """Управляет отдельными вызовами без сети и реальных задержек."""

    def __init__(self) -> None:
        super().__init__()
        self.gates: dict[str, asyncio.Event] = {}
        self.started: list[str] = []
        self.next_id = 0
        self.healthy = True

    async def transcribe(self, wav: bytes) -> str:
        identifier = f"call_{self.next_id}"
        self.next_id += 1
        self.calls.append(wav)
        self.started.append(identifier)
        if not self.healthy:
            raise AsrError("контролируемый сбой")
        gate = self.gates.get(identifier)
        if gate is not None:
            await gate.wait()
        return f"текст {identifier}"

    async def health(self) -> bool:
        self.health_calls += 1
        return self.healthy


def job(kind: str, identifier: str, *, order: int = 0) -> AsrJob:
    return AsrJob(
        PARTIAL_REMOTE if kind == "partial" else FINAL_REMOTE,
        identifier,
        "remote",
        kind,
        b"\x01\x00" * 320,
        order * 1_000_000,
        order * 1_000_000 + 20_000,
        time.monotonic(),
    )


def reviewed_session(client: ControlledAsr) -> tuple[Session, list[dict]]:
    messages: list[dict] = []

    async def send(message: dict) -> None:
        messages.append(message)

    service = AsrService(client, health_interval_s=3600)
    service.status = "ready"
    session = Session(
        Settings(session_token=SecretStr("offline-review"), frame_ms=20),
        service,
        send,
        FakeVad,
    )
    session.state = "active"
    return session, messages


@pytest.mark.asyncio
async def test_slow_partial_never_follows_final_or_resets_new_draft():
    # Ревью 1: медленный partial, быстрый final, затем partial новой реплики.
    client = ControlledAsr()
    client.gates["call_0"] = asyncio.Event()
    session, messages = reviewed_session(client)
    channel = session.channels["remote"]
    old_id = "u_remote_00000001"
    channel.utterance_id = old_id
    channel.vad.draft_inflight = True
    partial_task = asyncio.create_task(session._execute_job(job("partial", old_id)))
    await asyncio.sleep(0)
    await session.finalize_segment(
        channel, SpeechSegment(b"\x01\x00" * 320, 0, 20_000)
    )
    await asyncio.wait_for(session.scheduler.drain(), timeout=0.5)
    assert [m["type"] for m in messages].count("transcript_final") == 1
    new_id = "u_remote_00000002"
    channel.utterance_id = new_id
    channel.vad.draft_inflight = True
    client.gates["call_0"].set()
    await asyncio.wait_for(partial_task, timeout=0.5)
    assert channel.vad.draft_inflight is True
    assert not [m for m in messages if m["type"] == "transcript_partial"]
    await close_session(session)


@pytest.mark.asyncio
async def test_stop_cancels_without_new_asr_requests():
    # Ревью 2: stop не flush-ит VAD и не создаёт новых ASR-запросов; app закрывает 1000.
    client = ControlledAsr()
    client.gates["call_0"] = asyncio.Event()
    session, messages = reviewed_session(client)
    session.channels["remote"].vad._start_us = 0
    session.channels["remote"].vad._chunks = [b"\x01\x00" * 512]
    session.channels["remote"].vad._samples = 512
    session.channels["remote"].vad._speech_end_us = 32_000
    assert session._submit_final(job("final", "u_remote_1"))
    await asyncio.sleep(0.02)
    assert len(client.calls) == 1
    stop = await session.handle_text(json.dumps({
        "type": "stop", "session_id": session.session_id
    }))
    assert stop.type == "stop"
    assert len(client.calls) == 1
    await session.close()
    assert not [m for m in messages if m["type"] == "transcript_final"]
    await session.asr.close()


def test_websocket_stop_closes_1000_without_flushing_new_asr_job():
    # Ревью 2: на транспортном уровне stop завершается 1000 без нового ASR-вызова.
    client = ControlledAsr()
    client.gates["call_0"] = asyncio.Event()
    service = AsrService(client)
    service.status = "ready"
    app = create_app(
        Settings(session_token=SecretStr("offline-review"), frame_ms=20),
        asr_service=service,
        model_factory=FakeVad,
    )
    with TestClient(app) as http:
        with http.websocket_connect(
            "/ws", headers={"Authorization": "Bearer offline-review"}
        ) as ws:
            ws.send_json({"type": "hello", "version": 1, "client": "review"})
            session_id = ws.receive_json()["session_id"]
            ws.receive_json()  # asr_status
            ws.send_json({"type": "stop", "session_id": session_id})
            with pytest.raises(WebSocketDisconnect) as closed:
                ws.receive_json()
            assert closed.value.code == 1000
    assert client.calls == []


@pytest.mark.asyncio
async def test_ping_answers_while_pause_asr_is_stuck():
    # Ревью 3: pause запускает фоновый drain, receive loop продолжает ping/pong.
    client = ControlledAsr()
    client.gates["call_0"] = asyncio.Event()
    session, messages = reviewed_session(client)
    channel = session.channels["remote"]
    channel.vad._start_us = 0
    channel.vad._chunks = [b"\x01\x00" * 1600]
    channel.vad._samples = 1600
    channel.vad._speech_end_us = 100_000
    started = time.monotonic()
    await session.handle_text(json.dumps({"type": "pause", "session_id": session.session_id}))
    await asyncio.sleep(0.02)
    assert session.state == "paused"
    assert len(client.calls) == 1
    await session.handle_text(json.dumps({"type": "ping", "ping_id": "p_stuck"}))
    assert time.monotonic() - started < 1.0
    assert any(m.get("type") == "pong" and m.get("ping_id") == "p_stuck" for m in messages)
    await close_session(session)


@pytest.mark.asyncio
async def test_successful_asr_and_health_recover_degraded_to_ready():
    # Ревью 4: успешный transcribe и успешный health возвращают ready с событием.
    client = ControlledAsr()
    service = AsrService(client, health_interval_s=0.01)
    states: list[str] = []

    async def listener(status: str) -> None:
        states.append(status)

    service.subscribe(listener)
    await service._set_status("degraded")
    assert await service.transcribe(b"wav") == "текст call_0"
    assert service.status == "ready" and states[-1] == "ready"
    await service._set_status("degraded")
    task = asyncio.create_task(service._health_loop())
    await asyncio.sleep(0.03)
    task.cancel()
    await asyncio.gather(task, return_exceptions=True)
    assert service.status == "ready" and states[-1] == "ready"
    await service.close()


@pytest.mark.asyncio
async def test_failed_final_retries_after_health_recovery_without_duplicates():
    # Ревью 5: исчерпанный retry сохраняет PCM/метаданные и повторяется после ready.
    client = ControlledAsr()
    client.healthy = False
    session, messages = reviewed_session(client)
    original = job("final", "u_remote_retry")
    await session._execute_job(original)
    assert len(client.calls) == 2
    assert len(session._retry_finals) == 1
    saved = session._retry_finals[0]
    assert saved.job.pcm == original.pcm
    assert saved.job.t_start == original.t_start and saved.job.t_end == original.t_end
    client.healthy = True
    session.asr.health_interval_s = 0.01
    session.asr.subscribe(session.asr_status_changed)
    health_task = asyncio.create_task(session.asr._health_loop())
    while session._retry_task is None:
        await asyncio.sleep(0.005)
    assert session._retry_task is not None
    await asyncio.wait_for(session._retry_task, timeout=0.5)
    await session.scheduler.drain()
    assert len(client.calls) == 3  # Два первичных + один успешный после восстановления.
    finals = [m for m in messages if m["type"] == "transcript_final"]
    assert len(finals) == 1
    assert finals[0]["utterance_id"] == "u_remote_retry"
    assert finals[0]["t_start"] == original.t_start and finals[0]["t_end"] == original.t_end
    assert not session._retry_finals
    health_task.cancel()
    await asyncio.gather(health_task, return_exceptions=True)
    # Повторное ready не создаёт дубликат уже отправленного финала.
    await session.asr_status_changed("ready")
    await asyncio.sleep(0)
    assert len(client.calls) == 3
    await close_session(session)


@pytest.mark.asyncio
async def test_retry_buffer_is_bounded_and_expires():
    # Ревью 5: retry PCM ограничен 30 с аудио и монотонным сроком хранения.
    client = ControlledAsr()
    session, _ = reviewed_session(client)
    session.settings.max_audio_buffer_s = 1
    for index in range(3):
        failed = job("final", f"u_remote_{index}")
        session._remember_failed_final(failed)
    assert session._retry_pcm_bytes <= 32_000
    session._retry_finals[0].expires_at = time.monotonic() - 1
    session._prune_retries(time.monotonic())
    assert all(item.expires_at > time.monotonic() for item in session._retry_finals)
    await close_session(session)


@pytest.mark.asyncio
async def test_finals_of_one_channel_execute_and_emit_in_order():
    # Ревью: два слота не должны менять порядок финалов одного канала.
    client = ControlledAsr()
    client.gates["call_0"] = asyncio.Event()
    session, messages = reviewed_session(client)
    first = job("final", "u_remote_1", order=0)
    second = job("final", "u_remote_2", order=1)
    assert session._submit_final(first)
    assert session._submit_final(second)
    await asyncio.sleep(0.03)
    assert len(client.calls) == 1  # Второй ждёт первый, несмотря на свободный слот.
    client.gates["call_0"].set()
    await asyncio.wait_for(session.scheduler.drain(), timeout=0.5)
    assert len(client.calls) == 2
    finals = [m for m in messages if m["type"] == "transcript_final"]
    assert [m["utterance_id"] for m in finals] == ["u_remote_1", "u_remote_2"]
    assert [u.utterance_id for u in session.context.items] == ["u_remote_1", "u_remote_2"]
    await close_session(session)
