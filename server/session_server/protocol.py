"""Модели JSON-сообщений и бинарное кадрирование протокола версии 1.

Спецификация: ``shared/protocol.md`` (задача 04). Модели не содержат сетевых
вызовов и не реализуют логику этапов 2–3: соответствующие поля лишь заложены.
"""

from __future__ import annotations

import struct
from typing import Annotated, Literal, Self

from pydantic import (
    AnyUrl,
    BaseModel,
    ConfigDict,
    Field,
    StringConstraints,
    TypeAdapter,
    field_validator,
    model_validator,
)

PROTOCOL_VERSION = 1
SAMPLE_RATE = 16_000
BYTES_PER_SAMPLE = 2
MIN_FRAME_MS = 20
MAX_FRAME_MS = 40
MAX_AUDIO_US = (2**64) - 1
MAX_SEQ = (2**32) - 1
RESYNC_FLAG = 1 << 0

_AUDIO_HEADER = struct.Struct("<BBBBIQ")
AUDIO_HEADER_SIZE = _AUDIO_HEADER.size

Source = Literal["mic", "remote"]
_SOURCE_TO_CODE = {"mic": 0, "remote": 1}
_CODE_TO_SOURCE = {value: key for key, value in _SOURCE_TO_CODE.items()}

Identifier = Annotated[
    str,
    StringConstraints(pattern=r"^[A-Za-z0-9][A-Za-z0-9._:-]{0,127}$"),
]
SessionId = Annotated[Identifier, Field(pattern=r"^s_[A-Za-z0-9][A-Za-z0-9._:-]{0,125}$")]
UtteranceId = Annotated[
    Identifier, Field(pattern=r"^u_[A-Za-z0-9][A-Za-z0-9._:-]{0,125}$")
]
RequestId = Annotated[
    Identifier, Field(pattern=r"^r_[A-Za-z0-9][A-Za-z0-9._:-]{0,125}$")
]
SessionTimeUs = Annotated[int, Field(ge=0, le=MAX_AUDIO_US)]
Seq = Annotated[int, Field(ge=0, le=MAX_SEQ)]


ProtocolVersion = Annotated[int, Field(strict=True, le=1, ge=1)]


class ProtocolModel(BaseModel):
    """Строгая модель: неизвестные поля запрещены, типы не угадываются."""

    model_config = ConfigDict(extra="forbid", strict=True)

    @model_validator(mode="before")
    @classmethod
    def reject_explicit_null(cls, data):
        """Необязательное поле опускается; JSON null в протоколе не используется."""

        if isinstance(data, dict):
            null_fields = [name for name, value in data.items() if value is None]
            if null_fields:
                raise ValueError(
                    "null запрещён; опустите поля: " + ", ".join(sorted(null_fields))
                )
        return data


class ClientMessage(ProtocolModel):
    type: str


class ServerMessage(ProtocolModel):
    type: str


class ResumeState(ProtocolModel):
    """Точка возобновления (этап 3); seq/time — граница буфера 30 с."""

    mic_seq: Seq | None = None
    mic_time_us: SessionTimeUs | None = None
    remote_seq: Seq | None = None
    remote_time_us: SessionTimeUs | None = None

    @model_validator(mode="after")
    def source_fields_are_paired(self) -> Self:
        for prefix in ("mic", "remote"):
            seq = getattr(self, f"{prefix}_seq")
            time_us = getattr(self, f"{prefix}_time_us")
            if (seq is None) != (time_us is None):
                raise ValueError("seq и time_us канала задаются вместе")
        return self


class ChannelAck(ProtocolModel):
    """Непрерывно подтверждённые seq; каналы подтверждаются независимо."""

    mic: Seq | None = None
    remote: Seq | None = None

    @model_validator(mode="after")
    def at_least_one_channel(self) -> Self:
        if self.mic is None and self.remote is None:
            raise ValueError("нужен ACK хотя бы одного канала")
        return self


class Hello(ClientMessage):
    type: Literal["hello"] = "hello"
    version: ProtocolVersion = PROTOCOL_VERSION
    client: str = Field(min_length=1, max_length=64)
    session_id: SessionId | None = None  # этап 3: возобновляемая сессия
    resume: ResumeState | None = None
    last_ack: ChannelAck | None = None

    @model_validator(mode="after")
    def resume_fields_are_paired(self) -> Self:
        if (self.session_id is None) != (self.resume is None):
            raise ValueError("session_id и resume задаются только вместе")
        return self


class HelloAck(ServerMessage):
    type: Literal["hello_ack"] = "hello_ack"
    version: ProtocolVersion = PROTOCOL_VERSION
    session_id: SessionId
    server_time_us: SessionTimeUs = 0
    audio_format: Literal["pcm16_mono_16000"] = "pcm16_mono_16000"
    frame_ms: Literal[20, 40] = 20
    features: list[
        Literal["request_answer", "set_outputs", "auto_answer", "search", "voice", "resume"]
    ] = Field(min_length=1, max_length=6)
    vad_pause_ms: Annotated[int, Field(ge=100, le=5000)] = 700
    max_audio_buffer_s: Annotated[int, Field(ge=1, le=300)] = 30
    ack_seq: ChannelAck | None = None

    @model_validator(mode="after")
    def features_are_unique(self) -> Self:
        if len(self.features) != len(set(self.features)):
            raise ValueError("features не должны повторяться")
        return self


class SessionMessage(ClientMessage):
    session_id: SessionId


class Start(SessionMessage):
    type: Literal["start"] = "start"


class Pause(SessionMessage):
    type: Literal["pause"] = "pause"


class Resume(SessionMessage):
    type: Literal["resume"] = "resume"


class Stop(SessionMessage):
    type: Literal["stop"] = "stop"


class RequestAnswer(SessionMessage):
    type: Literal["request_answer"] = "request_answer"
    request_id: RequestId
    utterance_id: UtteranceId | None = None


class SetOutputs(SessionMessage):
    type: Literal["set_outputs"] = "set_outputs"
    short: bool = True
    details: bool = False  # этап 2
    voice: bool = False  # этап 3
    auto_answer: bool = False  # этап 2: отсутствие поля сохраняет поведение 08b

    @model_validator(mode="after")
    def at_least_one_output(self) -> Self:
        if not (self.short or self.details or self.voice):
            raise ValueError("нужно оставить хотя бы один вывод")
        return self


class RetrySearch(SessionMessage):
    """Запрос повтора поиска (этап 2)."""

    type: Literal["retry_search"] = "retry_search"
    request_id: RequestId


class Ping(ClientMessage):
    type: Literal["ping"] = "ping"
    ping_id: Identifier


class TranscriptPartial(ServerMessage):
    type: Literal["transcript_partial"] = "transcript_partial"
    session_id: SessionId
    source: Literal["remote"] = "remote"
    utterance_id: UtteranceId
    text: str = Field(min_length=1, max_length=20_000)
    t_start: SessionTimeUs
    t_end: SessionTimeUs

    @model_validator(mode="after")
    def valid_interval(self) -> Self:
        if self.t_end <= self.t_start:
            raise ValueError("t_end должен быть позже t_start")
        return self


class TranscriptFinal(TranscriptPartial):
    type: Literal["transcript_final"] = "transcript_final"
    source: Source


class AnswerStarted(ServerMessage):
    type: Literal["answer_started"] = "answer_started"
    session_id: SessionId
    request_id: RequestId
    utterance_id: UtteranceId
    trigger: Literal["hotkey", "auto"] = "hotkey"


class AnswerDelta(ServerMessage):
    type: Literal["answer_delta"] = "answer_delta"
    session_id: SessionId
    request_id: RequestId
    part: Literal["short", "details"] = "short"
    seq: Annotated[int, Field(ge=0, le=(2**63) - 1)]
    delta: str = Field(min_length=1, max_length=20_000)


class AnswerDone(ServerMessage):
    type: Literal["answer_done"] = "answer_done"
    session_id: SessionId
    request_id: RequestId
    short: str = Field(max_length=20_000)
    details: str | None = Field(default=None, max_length=100_000)  # этап 2
    corrected: bool = False  # этап 2: подробности уточнили краткий ответ
    without_sources: bool = False  # этап 2: сбой поиска, не пустая выдача


class AnswerCancelled(ServerMessage):
    type: Literal["answer_cancelled"] = "answer_cancelled"
    session_id: SessionId
    request_id: RequestId
    reason: Literal["superseded", "stop", "not_needed"] = "superseded"


class SearchStatus(ServerMessage):
    """Состояние поиска (этап 2)."""

    type: Literal["search_status"] = "search_status"
    session_id: SessionId
    request_id: RequestId
    status: Literal["started", "completed", "empty", "failed", "cancelled"]
    query: str | None = Field(default=None, min_length=1, max_length=500)
    message: str | None = Field(default=None, max_length=500)


class SourceItem(ProtocolModel):
    """URL хранится для проверки отдельно от исходной строки сериализации."""

    title: str = Field(min_length=1, max_length=500)
    url: str = Field(min_length=1, max_length=2048)
    snippet: str = Field(default="", max_length=5000)

    @field_validator("url")
    @classmethod
    def validate_http_url(cls, value: str) -> str:
        parsed = AnyUrl(value)
        if parsed.scheme not in ("http", "https") or parsed.username or parsed.password:
            raise ValueError("источник должен иметь HTTP(S) URL без учётных данных")
        return value


class Sources(ServerMessage):
    """До пяти источников (этап 2) с абсолютными HTTP(S) URL."""

    type: Literal["sources"] = "sources"
    session_id: SessionId
    request_id: RequestId
    items: list[SourceItem] = Field(max_length=5)


class Gap(ServerMessage):
    """Пропущенный интервал аудио (этап 3)."""

    type: Literal["gap"] = "gap"
    session_id: SessionId
    source: Source
    t_start: SessionTimeUs
    t_end: SessionTimeUs
    reason: Literal["seq_gap", "buffer_expired", "session_expired"]

    @model_validator(mode="after")
    def positive_interval(self) -> Self:
        if self.t_end <= self.t_start:
            raise ValueError("интервал gap должен быть непустым")
        return self


class AsrStatus(ServerMessage):
    type: Literal["asr_status"] = "asr_status"
    session_id: SessionId
    status: Literal["starting", "ready", "degraded", "unavailable"]
    message: str | None = Field(default=None, max_length=500)


ErrorCode = Literal[
    "bad_message",
    "invalid_state",
    "unknown_session",
    "audio_format",
    "audio_gap",
    "utterance_not_found",
    "request_in_progress",
    "duplicate_request",
    "asr_unavailable",
    "llm_unavailable",
    "llm_timeout",
    "llm_empty",
    "search_unavailable",
    "rate_limited",
    "internal_error",
]


class Error(ServerMessage):
    type: Literal["error"] = "error"
    session_id: SessionId | None = None
    code: ErrorCode
    message: str = Field(min_length=1, max_length=500)
    retryable: bool
    request_id: RequestId | None = None


class Pong(ServerMessage):
    type: Literal["pong"] = "pong"
    session_id: SessionId
    ping_id: Identifier
    ack_seq: ChannelAck | None = None


ClientMessageType = Annotated[
    Hello
    | Start
    | Pause
    | Resume
    | Stop
    | RequestAnswer
    | SetOutputs
    | RetrySearch
    | Ping,
    Field(discriminator="type"),
]
ServerMessageType = Annotated[
    HelloAck
    | TranscriptPartial
    | TranscriptFinal
    | AnswerStarted
    | AnswerDelta
    | AnswerDone
    | AnswerCancelled
    | SearchStatus
    | Sources
    | Gap
    | AsrStatus
    | Error
    | Pong,
    Field(discriminator="type"),
]


class ClientEnvelope(ProtocolModel):
    """Дискриминированный разбор одного клиентского JSON-сообщения."""

    message: ClientMessageType


class ServerEnvelope(ProtocolModel):
    """Дискриминированный разбор одного серверного JSON-сообщения."""

    message: ServerMessageType


CLIENT_MESSAGE_ADAPTER = TypeAdapter(ClientMessageType)
SERVER_MESSAGE_ADAPTER = TypeAdapter(ServerMessageType)


class AudioFrame(ProtocolModel):
    """Разобранный кадр; PCM хранится в памяти и нигде не записывается."""

    source: Source
    seq: Seq
    capture_time_us: SessionTimeUs
    flags: Annotated[int, Field(ge=0, le=RESYNC_FLAG)] = 0
    pcm: bytes

    @field_validator("pcm")
    @classmethod
    def validate_pcm(cls, value: bytes) -> bytes:
        validate_pcm_size(len(value))
        return value

    @property
    def duration_ms(self) -> int:
        return len(self.pcm) * 1000 // (SAMPLE_RATE * BYTES_PER_SAMPLE)

    @property
    def resync(self) -> bool:
        return bool(self.flags & RESYNC_FLAG)


def validate_pcm_size(size: int) -> None:
    """Проверяет целые PCM16-сэмплы и длительность 20–40 мс."""

    if size % BYTES_PER_SAMPLE:
        raise ValueError("PCM16 должен содержать целое число сэмплов")
    duration_ms = size * 1000 / (SAMPLE_RATE * BYTES_PER_SAMPLE)
    if not MIN_FRAME_MS <= duration_ms <= MAX_FRAME_MS:
        raise ValueError("аудиокадр должен длиться 20–40 мс")


def pack_audio_frame(
    source: Source,
    seq: int,
    capture_time_us: int,
    pcm: bytes,
    *,
    flags: int = 0,
) -> bytes:
    """Упаковывает заголовок ``<BBBBIQ`` и PCM16 LE."""

    if source not in _SOURCE_TO_CODE:
        raise ValueError("источник должен быть mic или remote")
    if not isinstance(seq, int) or isinstance(seq, bool) or not 0 <= seq <= MAX_SEQ:
        raise ValueError("seq вне uint32")
    if (
        not isinstance(capture_time_us, int)
        or isinstance(capture_time_us, bool)
        or not 0 <= capture_time_us <= MAX_AUDIO_US
    ):
        raise ValueError("capture_time_us вне uint64")
    if not isinstance(flags, int) or isinstance(flags, bool) or not 0 <= flags <= RESYNC_FLAG:
        raise ValueError("поддерживается только флаг RESYNC (бит 0)")
    if not isinstance(pcm, bytes):
        raise TypeError("pcm должен быть bytes")
    validate_pcm_size(len(pcm))
    header = _AUDIO_HEADER.pack(
        PROTOCOL_VERSION, _SOURCE_TO_CODE[source], flags, 0, seq, capture_time_us
    )
    return header + pcm


def unpack_audio_frame(data: bytes) -> AudioFrame:
    """Строго разбирает один кадр; неизвестные версии/флаги отклоняются."""

    if not isinstance(data, bytes):
        raise TypeError("кадр должен быть bytes")
    if len(data) < _AUDIO_HEADER.size:
        raise ValueError("кадр короче заголовка")
    version, source_code, flags, reserved, seq, capture_time_us = _AUDIO_HEADER.unpack_from(data)
    if version != PROTOCOL_VERSION:
        raise ValueError("неподдерживаемая версия аудиокадра")
    if source_code not in _CODE_TO_SOURCE:
        raise ValueError("неизвестный источник аудиокадра")
    if flags & ~RESYNC_FLAG:
        raise ValueError("неизвестные флаги аудиокадра")
    if reserved:
        raise ValueError("резервный байт аудиокадра должен быть нулевым")
    return AudioFrame(
        source=_CODE_TO_SOURCE[source_code],
        seq=seq,
        capture_time_us=capture_time_us,
        flags=flags,
        pcm=data[_AUDIO_HEADER.size :],
    )
