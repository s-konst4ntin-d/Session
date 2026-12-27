"""Integration задачи 06: одна фикстура → ASR → request_answer → реальный Kimi."""

from __future__ import annotations

import os

import pytest
from fastapi.testclient import TestClient
from pydantic import SecretStr

from session_server.app import create_app
from session_server.protocol import pack_audio_frame
from session_server.settings import Settings
from tests.test_integration_asr import read_fixture

pytestmark = pytest.mark.integration


def test_question_answer_from_real_kimi():
    # Задача 06.8: один прогон фикстуры, без параллельной нагрузки и повторов для статистики.
    token = os.environ.get("SESSION_TOKEN")
    if not token:
        pytest.skip("Для integration-теста нужен SESSION_TOKEN")
    if not os.environ.get("AI_API_KEY"):
        pytest.skip("Для integration-теста нужен AI_API_KEY из .env")
    pcm, _ = read_fixture()
    app = create_app(
        Settings(
            session_token=SecretStr(token),
            ai_first_token_timeout_s=60,
            asr_health_interval_s=3600,
            active_idle_timeout_s=120,
        )
    )
    with TestClient(app) as client:
        with client.websocket_connect(
            "/ws", headers={"Authorization": f"Bearer {token}"}
        ) as ws:
            ws.send_json({"type": "hello", "version": 1, "client": "test-answer-integration"})
            ack = ws.receive_json()
            session_id = ack["session_id"]
            assert ws.receive_json()["type"] == "asr_status"
            ws.send_json({"type": "start", "session_id": session_id})
            frame_bytes = ack["frame_ms"] * 32
            for seq, offset in enumerate(range(0, len(pcm), frame_bytes)):
                chunk = pcm[offset : offset + frame_bytes].ljust(frame_bytes, b"\0")
                ws.send_bytes(pack_audio_frame(
                    "remote", seq, offset // 2 * 1_000_000 // 16_000, chunk
                ))
            for _ in range(30):
                event = ws.receive_json()
                if event["type"] == "transcript_final":
                    break
                assert event.get("code") != "asr_unavailable"
            else:
                pytest.fail("Нет transcript_final для фикстуры")
            ws.send_json({
                "type": "request_answer",
                "session_id": session_id,
                "request_id": "r_integration_answer",
            })
            answer = ""
            for _ in range(100):
                event = ws.receive_json()
                if event["type"] == "answer_delta":
                    assert event["part"] == "short" and event["delta"]
                    answer += event["delta"]
                elif event["type"] == "answer_done":
                    assert event["short"] == answer and answer.strip()
                    break
                else:
                    assert event["type"] != "error", event["code"]
            else:
                pytest.fail("Нет answer_done от реального Kimi")
            ws.send_json({"type": "stop", "session_id": session_id})
