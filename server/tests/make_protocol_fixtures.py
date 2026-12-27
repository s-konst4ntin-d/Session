"""Генератор эталонных сообщений задачи 04.

Запуск из контейнера: ``uv run python -m tests.make_protocol_fixtures``.
Бинарные кадры создаются исключительно через pack_audio_frame; PCM синтетический.
"""

from __future__ import annotations

import json
from pathlib import Path

from session_server.protocol import (
    AnswerDelta,
    AnswerStarted,
    HelloAck,
    RequestAnswer,
    TranscriptFinal,
    pack_audio_frame,
)

ROOT = Path(__file__).resolve().parents[2]
FIXTURES = ROOT / "shared" / "fixtures" / "protocol"
SESSION_ID = "s_01JZK7F4N4E7Q3N2F7X5J4N5YV"
UTTERANCE_ID = "u_remote_00000007"
REQUEST_ID = "r_00000001"


def build_fixtures() -> dict[str, bytes]:
    """Создаёт эталоны в памяти, не обращаясь к каталогу shared."""

    fixtures: dict[str, bytes] = {}

    def add_json(name: str, message) -> None:
        fixtures[name] = (
            json.dumps(
                message.model_dump(mode="json", exclude_none=True),
                ensure_ascii=False,
                separators=(",", ":"),
            )
            + "\n"
        ).encode("utf-8")

    add_json(
        "01_request_answer.json",
        RequestAnswer(
            session_id=SESSION_ID,
            request_id=REQUEST_ID,
            utterance_id=UTTERANCE_ID,
        ),
    )
    add_json(
        "02_transcript_final.json",
        TranscriptFinal(
            session_id=SESSION_ID,
            source="remote",
            utterance_id=UTTERANCE_ID,
            text="Когда будет готов ответ?",
            t_start=1_000_000,
            t_end=2_610_000,
        ),
    )
    add_json(
        "03_answer_started.json",
        AnswerStarted(
            session_id=SESSION_ID,
            request_id=REQUEST_ID,
            utterance_id=UTTERANCE_ID,
            trigger="hotkey",
        ),
    )
    add_json(
        "04_answer_delta.json",
        AnswerDelta(
            session_id=SESSION_ID,
            request_id=REQUEST_ID,
            part="short",
            seq=0,
            delta="Ответ будет ",
        ),
    )
    add_json(
        "05_hello_ack.json",
        HelloAck(
            session_id=SESSION_ID,
            server_time_us=0,
            features=["request_answer", "set_outputs"],
        ),
    )

    # Значения PCM специально малы и повторяемы: это не реальная аудиозапись.
    mic_pcm = b"".join(
        (index % 101 - 50).to_bytes(2, "little", signed=True) for index in range(320)
    )
    fixtures["06_audio_mic_20ms.bin"] = pack_audio_frame(
        source="mic", seq=0, capture_time_us=0, pcm=mic_pcm
    )
    remote_pcm = b"".join(
        ((index * 7) % 2001 - 1000).to_bytes(2, "little", signed=True)
        for index in range(640)
    )
    fixtures["07_audio_remote_40ms.bin"] = pack_audio_frame(
        source="remote",
        seq=4_294_967_295,
        capture_time_us=18_446_744_073_709_551_615,
        pcm=remote_pcm,
    )
    fixtures["08_audio_remote_resync_20ms.bin"] = pack_audio_frame(
        source="remote",
        seq=42,
        capture_time_us=1_234_567_890,
        flags=1,
        pcm=b"\x00\x00\xff\x7f" * 160,
    )
    return fixtures


def generate(output_dir: Path = FIXTURES) -> None:
    """Явная команда записи эталонов; тесты эту функцию не вызывают."""

    output_dir.mkdir(parents=True, exist_ok=True)
    for name, content in build_fixtures().items():
        (output_dir / name).write_bytes(content)


if __name__ == "__main__":
    generate()
