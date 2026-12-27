"""Явно запускаемый integration-тест задачи 05: одна фикстура → GigaAM."""

from __future__ import annotations

import json
import os
import re
import wave
from pathlib import Path

import numpy as np
import pytest
from fastapi.testclient import TestClient
from pydantic import SecretStr

from session_server.app import create_app
from session_server.protocol import pack_audio_frame
from session_server.settings import Settings

pytestmark = pytest.mark.integration
FIXTURES = Path(__file__).resolve().parents[2] / "bench" / "fixtures"


def read_fixture() -> tuple[bytes, list[str]]:
    phrases = json.loads((FIXTURES / "_phrases.json").read_text(encoding="utf-8"))
    with wave.open(str(FIXTURES / "phrase_00.wav"), "rb") as source:
        rate = source.getframerate()
        channels = source.getnchannels()
        width = source.getsampwidth()
        pcm = source.readframes(source.getnframes())
    if channels != 1 or width != 2:
        raise ValueError("ожидается фикстура PCM16 mono")
    samples = np.frombuffer(pcm, dtype="<i2").astype(np.float32)
    if rate != 16_000:
        positions = np.arange(0, len(samples), rate / 16_000)
        samples = np.interp(positions, np.arange(len(samples)), samples).astype(np.float32)
    # 800 мс тишины в конце гарантирует финал при настройке по умолчанию 700 мс.
    samples = np.concatenate((samples, np.zeros(12_800, dtype=np.float32)))
    pcm16 = np.clip(samples, -32768, 32767).astype("<i2").tobytes()
    return pcm16, phrases


def normalize(text: str) -> str:
    return re.sub(r"[^a-zа-яё0-9 ]", "", text.lower().replace("ё", "е"))


def test_fixture_through_ws_to_real_gigaam():
    # Задача 05.10: один запуск одной фикстуры, без нагрузочного сценария.
    token = os.environ.get("SESSION_TOKEN")
    if not token:
        pytest.skip("Для integration-теста нужен SESSION_TOKEN")
    if not (FIXTURES / "phrase_00.wav").is_file():
        pytest.skip("Нет эталонной аудиофикстуры")
    pcm, phrases = read_fixture()
    settings = Settings(
        session_token=SecretStr(token),
        vad_pause_ms=700,
        asr_health_interval_s=3600,
        active_idle_timeout_s=120,
    )
    app = create_app(settings)
    with TestClient(app) as client:
        with client.websocket_connect(
            "/ws", headers={"Authorization": f"Bearer {token}"}
        ) as ws:
            ws.send_json({"type": "hello", "version": 1, "client": "test-integration"})
            ack = ws.receive_json()
            session_id = ack["session_id"]
            assert ws.receive_json()["type"] == "asr_status"
            ws.send_json({"type": "start", "session_id": session_id})
            frame_bytes = 32 * ack["frame_ms"]
            for seq, offset in enumerate(range(0, len(pcm), frame_bytes)):
                chunk = pcm[offset : offset + frame_bytes]
                if len(chunk) < frame_bytes:
                    chunk = chunk.ljust(frame_bytes, b"\0")
                ws.send_bytes(
                    pack_audio_frame(
                        "remote", seq, offset // 2 * 1_000_000 // 16_000, chunk
                    )
                )
            deadline = 30
            for _ in range(deadline):
                event = ws.receive_json()
                if event["type"] == "transcript_final":
                    actual = normalize(event["text"])
                    expected = normalize(phrases[0])
                    # ITN/пунктуация могут отличаться, слова ожидаемой фразы — нет.
                    assert expected in actual
                    assert event["source"] == "remote"
                    break
                assert event.get("code") != "asr_unavailable"
            else:
                pytest.fail("GigaAM не вернул transcript_final за отведённое время")
            ws.send_json({"type": "stop", "session_id": session_id})
