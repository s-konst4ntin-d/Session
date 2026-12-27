"""Offline-проверки задачи 04: строгие JSON-модели, кадры и эталонные .bin."""

from __future__ import annotations

import hashlib
import json
import re
import struct
from pathlib import Path

import pytest
from pydantic import ValidationError

from session_server.protocol import (
    AUDIO_HEADER_SIZE,
    MAX_SEQ,
    AnswerDelta,
    AnswerDone,
    AsrStatus,
    ChannelAck,
    ClientMessageType,
    Error,
    Gap,
    Hello,
    HelloAck,
    RequestAnswer,
    ResumeState,
    Pong,
    SearchStatus,
    ServerMessageType,
    SetOutputs,
    SourceItem,
    TranscriptFinal,
    CLIENT_MESSAGE_ADAPTER,
    SERVER_MESSAGE_ADAPTER,
    pack_audio_frame,
    unpack_audio_frame,
)
from tests.make_protocol_fixtures import FIXTURES, build_fixtures, generate

PCM20_ZERO = b"\x00\x00" * 320
SOURCE_NAMES = {"mic": 0, "remote": 1}


def test_audio_frame_header_layout_and_roundtrip():
    # Задача 04, раскладка <BBBBIQ: версия/source/flags/reserved/seq/time + PCM.
    pcm = b"\x01\x02\xff\x7f" * 160
    packed = pack_audio_frame("remote", 0x78563412, 0x0102030405060708, pcm)
    assert AUDIO_HEADER_SIZE == 16
    assert packed[:16].hex(" ") == "01 01 00 00 12 34 56 78 08 07 06 05 04 03 02 01"
    assert packed[16:] == pcm
    frame = unpack_audio_frame(packed)
    assert frame.source == "remote"
    assert frame.seq == 0x78563412
    assert frame.capture_time_us == 0x0102030405060708
    assert frame.pcm == pcm
    assert frame.duration_ms == 20
    assert not frame.resync


@pytest.mark.parametrize("source,code", [("mic", 0), ("remote", 1)])
def test_audio_frame_duration_bounds(source, code):
    # PLAN.md «Протокол»: PCM16 mono 16 кГц, ровно 20–40 мс на кадр.
    for milliseconds in (20, 40):
        pcm = b"\x34\x12" * (32 * milliseconds // 2)
        packed = pack_audio_frame(source, 7, 20_000, pcm)
        assert packed[0] == 1
        assert packed[1] == code
        assert len(packed) == 16 + 32 * milliseconds
        assert unpack_audio_frame(packed).duration_ms == milliseconds


def test_audio_frame_uint_boundaries_and_resync():
    # Задача 04: uint32 seq, uint64 время и отдельный бит RESYNC.
    packed = pack_audio_frame(
        "mic", MAX_SEQ, 2**64 - 1, b"\x00\x00" * 640, flags=1
    )
    frame = unpack_audio_frame(packed)
    assert frame.seq == MAX_SEQ
    assert frame.capture_time_us == 2**64 - 1
    assert frame.resync
    assert frame.duration_ms == 40


@pytest.mark.parametrize(
    "kwargs",
    [
        {"source": "other", "seq": 0, "capture_time_us": 0, "pcm": PCM20_ZERO},
        {"source": "mic", "seq": -1, "capture_time_us": 0, "pcm": PCM20_ZERO},
        {"source": "mic", "seq": 2**32, "capture_time_us": 0, "pcm": PCM20_ZERO},
        {"source": "mic", "seq": True, "capture_time_us": 0, "pcm": PCM20_ZERO},
        {"source": "mic", "seq": 0, "capture_time_us": -1, "pcm": PCM20_ZERO},
        {"source": "mic", "seq": 0, "capture_time_us": 2**64, "pcm": PCM20_ZERO},
        {"source": "mic", "seq": 0, "capture_time_us": 0, "pcm": PCM20_ZERO, "flags": 2},
        {"source": "mic", "seq": 0, "capture_time_us": 0, "pcm": PCM20_ZERO, "flags": True},
    ],
)
def test_pack_rejects_out_of_range_metadata(kwargs):
    # Задача 04: границы строгие, bool не является допустимым uint.
    with pytest.raises((ValueError, TypeError)):
        pack_audio_frame(**kwargs)


@pytest.mark.parametrize(
    "pcm",
    [
        b"",
        b"\x00" * 319,
        b"\x00" * 641,
        b"\x00" * 1281,
        b"\x00" * 320,
    ],
)
def test_audio_rejects_wrong_pcm_size(pcm):
    # 320 байт — 10 мс, не 20; нечётный размер не содержит целые PCM16-сэмплы.
    with pytest.raises(ValueError):
        pack_audio_frame("mic", 0, 0, pcm)


@pytest.mark.parametrize(
    "mutate,match",
    [
        (lambda b: b[:15], "короче"),
        (lambda b: bytes([2]) + b[1:], "версия"),
        (lambda b: b[:1] + b"\x02" + b[2:], "источник"),
        (lambda b: b[:2] + b"\x80" + b[3:], "флаги"),
        (lambda b: b[:3] + b"\x01" + b[4:], "резервный"),
    ],
)
def test_unpack_rejects_invalid_header(mutate, match):
    # Задача 05 тест разбора: повреждённые заголовки не угадываются.
    packed = bytearray(pack_audio_frame("remote", 1, 2, PCM20_ZERO))
    with pytest.raises(ValueError, match=match):
        unpack_audio_frame(bytes(mutate(packed)))


def test_unpack_rejects_non_bytes_and_bad_payload_length():
    with pytest.raises(TypeError):
        unpack_audio_frame(bytearray(656))
    with pytest.raises(ValueError, match="20–40"):
        unpack_audio_frame(pack_audio_frame("mic", 0, 0, PCM20_ZERO) + b"\x00" * 1280)


def test_client_discriminated_models_roundtrip():
    # Задача 04: request_answer с опциональным utterance_id и ping без session_id.
    request = CLIENT_MESSAGE_ADAPTER.validate_python(
        {
            "type": "request_answer",
            "session_id": "s_A",
            "request_id": "r_1",
            "utterance_id": "u_remote_1",
        }
    )
    assert isinstance(request, RequestAnswer)
    assert request.utterance_id == "u_remote_1"
    latest = CLIENT_MESSAGE_ADAPTER.validate_python(
        {"type": "request_answer", "session_id": "s_A", "request_id": "r_2"}
    )
    assert latest.utterance_id is None
    ping = CLIENT_MESSAGE_ADAPTER.validate_python({"type": "ping", "ping_id": "p_1"})
    assert ping.type == "ping"
    hello = CLIENT_MESSAGE_ADAPTER.validate_python(
        {"type": "hello", "version": 1, "client": "test"}
    )
    assert isinstance(hello, Hello)


@pytest.mark.parametrize(
    "data",
    [
        {"type": "request_answer", "session_id": "s_A", "request_id": "bad"},
        {"type": "request_answer", "session_id": "bad", "request_id": "r_1"},
        {"type": "request_answer", "session_id": "s_A", "request_id": "r_1", "extra": 1},
        {"type": "set_outputs", "session_id": "s_A", "short": 1},
        {"type": "hello", "version": 2, "client": "test"},
        {"type": "hello", "version": True, "client": "test"},
        {"type": "hello", "version": 1.0, "client": "test"},
        {"type": "hello", "version": "1", "client": "test"},
        {"type": "request_answer", "session_id": " s_A ", "request_id": "r_1"},
        {"type": "request_answer", "session_id": "s_A", "request_id": "r_1", "utterance_id": None},
        {"type": "unknown"},
    ],
)
def test_client_models_reject_invalid_fields(data):
    # Спецификация: префиксы ID, extra=forbid и строгие JSON-типы.
    with pytest.raises(ValidationError):
        CLIENT_MESSAGE_ADAPTER.validate_python(data)


def test_optional_fields_are_omitted_not_null():
    # Единое правило протокола: Optional означает отсутствие, не JSON null.
    invalid = [
        (Hello, {"client": "test", "session_id": None}),
        (RequestAnswer, {"session_id": "s_A", "request_id": "r_A", "utterance_id": None}),
        (SearchStatus, {"session_id": "s_A", "request_id": "r_A", "status": "started", "query": None}),
        (Pong, {"session_id": "s_A", "ping_id": "p_A", "ack_seq": None}),
        (Error, {"code": "audio_gap", "message": "Пропуск", "retryable": False, "request_id": None}),
        (ChannelAck, {"mic": None}),
        (HelloAck, {"session_id": "s_A", "features": ["request_answer"], "ack_seq": None}),
        (Hello, {"client": "test", "last_ack": None}),
        (AnswerDone, {"session_id": "s_A", "request_id": "r_A", "short": "", "details": None}),
        (AsrStatus, {"session_id": "s_A", "status": "ready", "message": None}),
        (ResumeState, {"mic_seq": None}),
    ]
    for model, data in invalid:
        with pytest.raises(ValidationError):
            model.model_validate(data)
    request = RequestAnswer(session_id="s_A", request_id="r_A")
    assert request.utterance_id is None
    assert "utterance_id" not in request.model_dump(exclude_none=True)
    ack = ChannelAck(remote=80)
    assert ack.mic is None
    assert ack.model_dump(exclude_none=True) == {"remote": 80}


@pytest.mark.parametrize(
    "data",
    [
        {"type": "hello_ack", "version": True, "session_id": "s_A", "features": ["request_answer"]},
        {"type": "hello_ack", "version": 1.0, "session_id": "s_A", "features": ["request_answer"]},
        {"type": "hello_ack", "version": "1", "session_id": "s_A", "features": ["request_answer"]},
    ],
)
def test_server_version_requires_strict_integer_one(data):
    with pytest.raises(ValidationError):
        SERVER_MESSAGE_ADAPTER.validate_python(data)


def test_hello_resume_requires_session_id_pair():
    with pytest.raises(ValidationError):
        Hello(client="test", session_id="s_A")
    with pytest.raises(ValidationError):
        Hello(client="test", resume=ResumeState())
    hello = Hello(client="test", session_id="s_A", resume=ResumeState())
    assert hello.session_id == "s_A"


def test_ack_tracks_channels_independently():
    # Пример протокола: mic кадров не было, поэтому mic отсутствует, а remote=80.
    pong = SERVER_MESSAGE_ADAPTER.validate_python(
        {
            "type": "pong",
            "session_id": "s_A",
            "ping_id": "p_1",
            "ack_seq": {"remote": 80},
        }
    )
    assert pong.ack_seq.remote == 80
    assert pong.ack_seq.mic is None
    assert pong.model_dump(exclude_none=True)["ack_seq"] == {"remote": 80}
    with pytest.raises(ValidationError):
        ChannelAck()


def test_url_serialization_preserves_original_string():
    source = SourceItem(title="Документ", url="https://example.com")
    assert source.url == "https://example.com"
    assert source.model_dump(mode="json")["url"] == "https://example.com"


def test_outputs_require_one_and_resume_pairs_fields():
    # Этапы 2–3 заложены, но невозможные комбинации отклоняются уже в протоколе.
    with pytest.raises(ValidationError):
        SetOutputs(session_id="s_A", short=False, details=False, voice=False)
    assert SetOutputs(session_id="s_A", short=False, details=False, voice=True).voice
    with pytest.raises(ValidationError):
        ResumeState(mic_seq=1)
    state = ResumeState(mic_seq=1, mic_time_us=20_000)
    assert state.remote_seq is None


def test_server_models_and_interval_validation():
    # Идентификаторы ответа сохраняются; delta — добавка с независимым seq.
    with pytest.raises(ValidationError):
        HelloAck(
            session_id="s_A",
            features=["request_answer", "request_answer"],
        )
    assert SourceItem(title="Документ", url="https://example.com/doc").url == "https://example.com/doc"
    for url in ("file:///tmp/a", "https://user:password@example.com/a"):
        with pytest.raises(ValidationError):
            SourceItem(title="Недопустимый источник", url=url)
    delta = SERVER_MESSAGE_ADAPTER.validate_python(
        {
            "type": "answer_delta",
            "session_id": "s_A",
            "request_id": "r_A",
            "part": "details",
            "seq": 3,
            "delta": " [1]",
        }
    )
    assert isinstance(delta, AnswerDelta)
    assert delta.delta == " [1]"
    with pytest.raises(ValidationError):
        TranscriptFinal(
            session_id="s_A",
            source="remote",
            utterance_id="u_A",
            text="x",
            t_start=10,
            t_end=10,
        )
    with pytest.raises(ValidationError):
        Gap(session_id="s_A", source="mic", t_start=10, t_end=10, reason="seq_gap")
    error = Error(code="audio_gap", message="Пропуск аудио", retryable=False)
    assert error.session_id is None


def test_json_fixtures_match_models_and_adapter():
    # Эталоны в shared только читаются; свежая генерация выполняется в памяти.
    generated = build_fixtures()
    json_paths = sorted(FIXTURES.glob("*.json"))
    assert len(json_paths) == 5
    for path in json_paths:
        assert path.read_bytes() == generated[path.name]
        data = json.loads(path.read_text(encoding="utf-8"))
        if data["type"] == "request_answer":
            parsed = CLIENT_MESSAGE_ADAPTER.validate_python(data)
        else:
            parsed = SERVER_MESSAGE_ADAPTER.validate_python(data)
        expected = json.dumps(
            parsed.model_dump(mode="json", exclude_none=True),
            ensure_ascii=False,
            separators=(",", ":"),
        )
        assert path.read_text(encoding="utf-8") == expected + "\n"


def test_binary_fixtures_match_in_memory_generation_and_roundtrip():
    # Критерий 04: рабочий packer сравнивается с неизменяемыми эталонами.
    generated = build_fixtures()
    paths = sorted(FIXTURES.glob("*.bin"))
    assert len(paths) == 3
    for path in paths:
        raw = path.read_bytes()
        assert raw == generated[path.name]
        frame = unpack_audio_frame(raw)
        regenerated = pack_audio_frame(
            frame.source,
            frame.seq,
            frame.capture_time_us,
            frame.pcm,
            flags=frame.flags,
        )
        assert regenerated == raw
        # Независимая распаковка не повторяет только нашу реализацию.
        version, source, flags, reserved, seq, time_us = struct.unpack_from("<BBBBIQ", raw)
        assert (version, flags, reserved) == (1, frame.flags, 0)
        assert source == SOURCE_NAMES[frame.source]
        assert (seq, time_us) == (frame.seq, frame.capture_time_us)
        assert raw[16:] == frame.pcm


def test_fixture_tests_do_not_rewrite_shared(tmp_path, monkeypatch):
    # Явная запись разрешена генератору в назначенный каталог, не тестам shared.
    before = {path: hashlib.sha256(path.read_bytes()).hexdigest() for path in FIXTURES.iterdir()}

    def forbidden_write(*args, **kwargs):
        raise AssertionError("тест не должен записывать shared")

    monkeypatch.setattr(Path, "write_bytes", forbidden_write)
    monkeypatch.setattr(Path, "write_text", forbidden_write)
    generated = build_fixtures()
    assert len(generated) == 8
    monkeypatch.undo()
    output = tmp_path / "fixtures"
    generate(output)
    assert {path.name: path.read_bytes() for path in output.iterdir()} == generated
    after = {path: hashlib.sha256(path.read_bytes()).hexdigest() for path in FIXTURES.iterdir()}
    assert after == before


def test_binary_headers_match_independent_hex_from_readme():
    # Проверка байтов не зависит ни от моделей, ни от pack_audio_frame.
    readme = (FIXTURES / "README.md").read_text(encoding="utf-8")
    for name in ("06_audio_mic_20ms.bin", "08_audio_remote_resync_20ms.bin"):
        section = readme.split(f"### Заголовок {name}\n", 1)[1]
        hex_text = re.search(r"```text\n([0-9a-f ]+)\n```", section).group(1)
        expected_header = bytes.fromhex(hex_text)
        assert len(expected_header) == AUDIO_HEADER_SIZE
        assert (FIXTURES / name).read_bytes()[:AUDIO_HEADER_SIZE] == expected_header
