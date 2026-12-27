"""Состояние одной WSS-сессии: кадры, VAD, очередь ASR и очистка."""

from __future__ import annotations

import asyncio
import itertools
import json
import logging
import time
import uuid
from collections import OrderedDict, deque
from collections.abc import Awaitable, Callable
from dataclasses import dataclass
from typing import Literal

from pydantic import ValidationError

from .answer import AnswerManager
from .asr import AsrService
from .audio import AudioRingBuffer, PendingPcm, pcm_to_wav
from .context import GAP_SOURCE, FinalUtterance, SessionContext
from .llm import ShortAnswerClient
from .protocol import (
    CLIENT_MESSAGE_ADAPTER,
    AudioFrame,
    ChannelAck,
    ClientMessageType,
    Error,
    Gap,
    Hello,
    Pause,
    Ping,
    Pong,
    RequestAnswer,
    Resume,
    RetrySearch,
    SetOutputs,
    Start,
    Stop,
    TranscriptFinal,
    TranscriptPartial,
    unpack_audio_frame,
)
from .scheduler import (
    FINAL_MIC,
    FINAL_REMOTE,
    PARTIAL_REMOTE,
    AsrJob,
    AsrScheduler,
)
from .settings import Settings
from .summary import SummaryManager
from .vad import ChannelVad, SileroOnnx, SpeechSegment, WINDOW_SAMPLES, run_vad

logger = logging.getLogger(__name__)
SendMessage = Callable[[dict], Awaitable[None]]
SessionState = Literal["idle", "active", "paused", "stopped"]
# Терминальные события ответов и transcript_final, выданные не раньше чем за столько
# секунд до обрыва, повторяются после возобновления: разрыв обнаруживается с
# задержкой до таймаута WS (active_idle_timeout_s), поэтому поле берётся не меньше
# него: Session.replay_margin_s = max(REPLAY_MARGIN_S, active_idle_timeout_s).
REPLAY_MARGIN_S = 60.0
# Сколько последних transcript_final помнить для повтора после возобновления.
UNDELIVERED_FINALS_LIMIT = 200
MASK32 = 0xFFFFFFFF


# Учёт обработанных реплик хранит только последние N идентификаторов: на звонке в
# несколько часов память сессии не должна расти по числу реплик (задача 11).
RECENT_IDS_LIMIT = 256


class RecentIds:
    """Множество последних maxlen идентификаторов (вытесняется самый старый)."""

    def __init__(self, maxlen: int = RECENT_IDS_LIMIT) -> None:
        self.maxlen = maxlen
        self._items: OrderedDict[str, None] = OrderedDict()

    def add(self, item: str) -> None:
        self._items[item] = None
        self._items.move_to_end(item)
        while len(self._items) > self.maxlen:
            self._items.popitem(last=False)

    def discard(self, item: str) -> None:
        self._items.pop(item, None)

    def clear(self) -> None:
        self._items.clear()

    def __contains__(self, item: object) -> bool:
        return item in self._items

    def __len__(self) -> int:
        return len(self._items)


@dataclass(eq=False, slots=True)
class Connection:
    """Текущее WebSocket-подключение сессии; у осиротевшей сессии его нет."""

    send: SendMessage
    # Закрывает подключение, вытесняемое возобновлением с нового сокета.
    close: Callable[[], Awaitable[None]] | None = None
    broken: bool = False


class SequenceTracker:
    """Последний принятый кадр и отдельный непрерывный ACK для каждого канала."""

    def __init__(self) -> None:
        self.last: dict[str, int] = {}
        # Время захвата последнего принятого кадра канала (для границ gap).
        self.last_time: dict[str, int] = {}
        self.contiguous: dict[str, int] = {}
        self.blocked: set[str] = set()
        self.gaps = 0
        self.duplicates = 0

    def is_duplicate(self, frame: AudioFrame) -> bool:
        """seq не новее уже принятого (досылка после обрыва, повтор кадра)."""
        previous = self.last.get(frame.source)
        if previous is None:
            return False
        distance = (frame.seq - previous) & MASK32
        return distance == 0 or distance >= 2**31

    def rebase(self, source: str, seq: int) -> None:
        """Дыра перед кадром seq объявлена клиенту (gap): считать его непрерывным.

        ACK канала продолжится с этого кадра, а не застынет на значении до дыры.
        """
        self.last[source] = (seq - 1) & MASK32
        self.blocked.discard(source)

    def accept(self, frame: AudioFrame) -> tuple[bool, int]:
        accepted, missing = self._accept(frame)
        if accepted:
            self.last_time[frame.source] = frame.capture_time_us
        return accepted, missing

    def _accept(self, frame: AudioFrame) -> tuple[bool, int]:
        previous = self.last.get(frame.source)
        if previous is None:
            self.last[frame.source] = frame.seq
            if frame.seq != 0:
                # Первый кадр с пропуском обрабатывается, но ACK ещё не существует.
                self.blocked.add(frame.source)
                self.gaps += frame.seq
                return True, frame.seq
            self.contiguous[frame.source] = 0
            return True, 0
        expected = (previous + 1) & 0xFFFFFFFF
        distance = (frame.seq - previous) & 0xFFFFFFFF
        if distance == 0 or distance >= 2**31:
            self.duplicates += 1
            return False, 0
        self.last[frame.source] = frame.seq
        if frame.seq != expected and not frame.resync:
            self.blocked.add(frame.source)
            missing = distance - 1
            self.gaps += missing
            return True, missing
        if frame.source not in self.blocked:
            self.contiguous[frame.source] = frame.seq
        return True, 0

    def ack(self) -> ChannelAck | None:
        if not self.contiguous:
            return None
        return ChannelAck(**self.contiguous)


class AudioChannel:
    """Ограниченный входной PCM, независимый VAD и черновики remote."""

    def __init__(
        self,
        source: str,
        model: SileroOnnx,
        session: Session,
    ) -> None:
        self.source = source
        self.session = session
        self.pending = PendingPcm(session.settings.max_pending_pcm_bytes)
        self.recent = AudioRingBuffer(session.settings.max_audio_buffer_s)
        settings = session.settings
        self.vad = ChannelVad(
            model,
            threshold=settings.vad_threshold,
            pause_ms=(
                settings.vad_pause_remote_ms if source == "remote" else settings.vad_pause_ms
            ),
            min_speech_ms=settings.vad_min_speech_ms,
            split_pause_ms=settings.vad_split_pause_ms,
            max_utterance_s=settings.max_utterance_s,
            overlap_ms=settings.split_overlap_ms,
            preroll_ms=settings.vad_preroll_ms,
            padding_ms=settings.vad_padding_ms,
        )
        self.counter = itertools.count(1)
        self.utterance_id: str | None = None
        self.final_submitted = RecentIds()
        self._draft_lock = asyncio.Lock()

    def _id(self) -> str:
        return f"u_{self.source}_{next(self.counter):08d}"

    async def process(self, frame: AudioFrame) -> None:
        self.recent.append(frame.pcm, frame.capture_time_us)
        try:
            self.pending.append(frame.pcm, frame.capture_time_us)
        except OverflowError:
            await self.session.send_error(
                "rate_limited", "Превышен ограниченный буфер аудио", retryable=True
            )
            self.pending.clear()
            return
        while True:
            window = self.pending.take(WINDOW_SAMPLES * 2)
            if window is None:
                return
            pcm, timestamp = window
            # Один небольшой ONNX-вызов вынесен из event loop.
            probability = await run_vad(self.vad.model, pcm)
            segments = self.vad.process(pcm, timestamp, probability)
            for segment in segments:
                await self.session.finalize_segment(self, segment)
            if self.source == "remote" and self.vad.active:
                await self.maybe_draft()

    async def maybe_draft(self) -> None:
        """Не чаще 1–1,5 с, без ожидания слота и без повторного draft in-flight."""
        async with self._draft_lock:
            now = time.monotonic()
            settings = self.session.settings
            if self.vad.draft_inflight:
                return
            if (
                self.vad.last_draft_at is not None
                and now - self.vad.last_draft_at < settings.asr_partial_interval_s
            ):
                return
            utterance_id = self.utterance_id or self._id()
            if utterance_id in self.final_submitted:
                return
            pcm = self.vad.draft_pcm()
            t_end = self.vad.t_end
            t_start = self.vad.t_start
            if (
                not pcm
                or t_start is None
                or t_end <= t_start
                or len(pcm) // 2 < self.vad.min_speech_samples
            ):
                return
            job = AsrJob(
                priority=PARTIAL_REMOTE,
                utterance_id=utterance_id,
                source="remote",
                kind="partial",
                pcm=pcm,
                t_start=t_start,
                t_end=t_end,
                submitted_at=now,
            )
            if not self.session.scheduler.submit(job):
                return
            self.utterance_id = utterance_id
            self.vad.last_draft_at = now
            self.vad.draft_inflight = True

    async def flush(self) -> None:
        segment = self.vad.flush()
        if segment is not None:
            await self.session.finalize_segment(self, segment)

    def clear(self) -> None:
        self.pending.clear()
        self.recent.clear()
        self.vad.reset()
        self.utterance_id = None
        self.final_submitted.clear()


@dataclass(slots=True)
class RetryFinal:
    job: AsrJob
    expires_at: float


class Session:
    """Вся память сессии удаляется close(); одна сессия = один WebSocket."""

    def __init__(
        self,
        settings: Settings,
        asr: AsrService,
        send: SendMessage,
        model_factory: Callable[[], SileroOnnx],
        answer_client: ShortAnswerClient | None = None,
        search_client=None,
    ) -> None:
        self.settings = settings
        self.asr = asr
        # Подключение меняется при возобновлении; None — сессия осиротела (задача 11).
        self.connection: Connection | None = Connection(send)
        self.detached_at: float | None = None
        self.created_at = time.monotonic()
        # Каналы, у которых первый кадр после возобновления ещё не пришёл.
        self._resume_pending: set[str] = set()
        self._gap_counter = 0
        self.replay_margin_s = max(REPLAY_MARGIN_S, settings.active_idle_timeout_s)
        # Недавние transcript_final: (время, сообщение, доставлено без ошибки сокета).
        # Только память сессии; текст реплик в журнал не пишется.
        self._recent_finals: deque[tuple[float, dict, bool]] = deque(
            maxlen=UNDELIVERED_FINALS_LIMIT
        )
        self.session_id = f"s_{uuid.uuid4().hex}"
        self.state: SessionState = "idle"
        self.channels = {
            source: AudioChannel(source, model_factory(), self)
            for source in ("mic", "remote")
        }
        self.sequences = SequenceTracker()
        # Фоновое резюме (задача 11): только если клиент модели умеет summarize.
        summarize = getattr(answer_client, "summarize", None)
        self.summary: SummaryManager | None = (
            SummaryManager(
                answer_client,
                trigger_chars=settings.summary_trigger_chars,
                interval_s=settings.summary_interval_s,
                max_chars=settings.summary_max_chars,
            )
            if callable(summarize)
            else None
        )
        self.context = SessionContext(
            settings.context_max_chars,
            on_evict=self.summary.add_evicted if self.summary is not None else None,
        )
        self.answers = (
            AnswerManager(
                self.session_id,
                self.context,
                answer_client,
                self.send,
                history_limit=settings.answer_history_limit,
                wait_final_s=settings.answer_wait_final_s,
                question_max_chars=settings.answer_question_max_chars,
                question_continue_s=settings.answer_question_continue_s,
                question_max_span_s=settings.answer_question_max_span_s,
                monologue_min_interval_s=settings.answer_monologue_min_interval_s,
                search_fallback=settings.answer_search_fallback,
                remote_needs_wait=self.remote_needs_wait,
                wait_remote_final=self.wait_remote_final,
                remote_speech=self.remote_speech_intervals,
                search_client=search_client,
                auto_answer=settings.auto_answer_default,
                summary=self.summary.get if self.summary is not None else None,
            )
            if answer_client is not None
            else None
        )
        self.scheduler = AsrScheduler(
            self._execute_job,
            slots=settings.asr_slots,
            queue_limit=settings.asr_queue_limit,
        )
        self.scheduler.start()
        self.closed = False
        # Только числа (время сегментов), без аудио и текста; размер ограничен.
        self._remote_speech: deque[tuple[int, int]] = deque(maxlen=256)
        self._finalized_ids = RecentIds()
        self._inflight: set[str] = set()
        self._pending_remote_context: set[str] = set()
        self._last_final: dict[str, str] = {}
        self._previous_final: dict[str, str] = {}
        self._completed_finals: dict[str, asyncio.Event] = {}
        self._pause_task: asyncio.Task | None = None
        self._drain_monitor: asyncio.Task | None = None
        self._pause_completed = asyncio.Event()
        self._pause_completed.set()
        self._pause_drained = True
        self._remote_final_changed = asyncio.Event()
        self._retry_finals: deque[RetryFinal] = deque()
        self._retry_pcm_bytes = 0
        self._retry_ids: set[str] = set()
        self._retry_task: asyncio.Task | None = None
        self._retry_lock = asyncio.Lock()

    def remote_speech_intervals(self) -> list[tuple[int, int]]:
        """Интервалы речи remote по VAD: завершённые сегменты и идущая речь (мкс)."""
        intervals = list(self._remote_speech)
        vad = self.channels["remote"].vad
        if vad.active and vad.t_start is not None and vad.t_end > vad.t_start:
            intervals.append((vad.t_start, vad.t_end))
        return intervals

    def remote_needs_wait(self) -> bool:
        """Активная речь или отправленный, но ещё не распознанный финал remote."""
        if self.channels["remote"].vad.active:
            return True
        if any(identifier.startswith("u_remote_") for identifier in self._inflight):
            return True
        if self._pending_remote_context:
            return True
        if any(
            item.job.source == "remote" and item.job.utterance_id not in self._finalized_ids
            for item in self._retry_finals
        ):
            return True
        # Первый вопрос сессии запускает ожидание в AnswerManager; здесь
        # возвращаем только реально незавершённые VAD/ASR-работы, иначе после
        # пустого/короткого финала ожидание не завершилось бы до тайм-аута.
        return False

    async def wait_remote_final(self) -> None:
        """Ждёт текущий сегмент и его ASR до внешнего answer_wait_final_s."""
        changed = self._remote_final_changed
        while self.remote_needs_wait():
            changed.clear()
            if not self.remote_needs_wait():
                return
            await changed.wait()

    async def send(self, message: dict) -> None:
        if self.closed:
            return
        connection = self.connection
        if connection is None or connection.broken:
            # Осиротевшая сессия: дельты и прочее не копятся (ответ повторится
            # терминалом), а финальные транскрипты ждут возобновления.
            self._remember_final(message, delivered=False)
            return
        try:
            await connection.send(message)
        except asyncio.CancelledError:
            raise
        except Exception:
            # Обрыв связи не должен ронять фоновые задачи сессии: подключение
            # помечается сломанным, сессия живёт до возобновления или TTL.
            connection.broken = True
            self._remember_final(message, delivered=False)
            logger.info("Отправка не удалась: подключение сессии оборвано")
            return
        # Тихий обрыв: пока сервер не заметил разрыв, отправка «успешна», хотя клиент
        # сообщение не получит. Поэтому и доставленные финалы помнятся недолго.
        self._remember_final(message, delivered=True)

    def _remember_final(self, message: dict, *, delivered: bool) -> None:
        if message.get("type") != "transcript_final":
            return
        now = time.monotonic()
        finals = self._recent_finals
        # Доставленные финалы старше окна повтора бесполезны; недоставленные ждут TTL.
        while finals and finals[0][2] and now - finals[0][0] > self.replay_margin_s:
            finals.popleft()
        finals.append((now, message, delivered))

    def attach(self, connection: Connection) -> Connection | None:
        """Новое подключение (возобновление); возвращает вытесненное прежнее."""
        previous = self.connection
        self.connection = connection
        return previous

    def detach(self, connection: Connection) -> bool:
        """Подключение закрыто: сессия остаётся, пока её не возобновят или не истечёт TTL."""
        if self.connection is not connection:
            return False
        self.connection = None
        self.detached_at = time.monotonic()
        return True

    def _hello_ack(self, *, resumed: bool) -> dict:
        features = ["request_answer", "set_outputs", "auto_answer", "search"]
        message = {
            "type": "hello_ack",
            "version": 1,
            "session_id": self.session_id,
            "server_time_us": (
                round((time.monotonic() - self.created_at) * 1_000_000) if resumed else 0
            ),
            "audio_format": "pcm16_mono_16000",
            "frame_ms": self.settings.frame_ms,
            "features": features + ["resume"] if resumed else features,
            "vad_pause_ms": self.settings.vad_pause_ms,
            "max_audio_buffer_s": self.settings.max_audio_buffer_s,
        }
        if resumed:
            ack = self.sequences.ack()
            if ack is not None:
                message["ack_seq"] = ack.model_dump(exclude_none=True)
        return message

    async def send_error(self, code: str, message: str, *, retryable: bool) -> None:
        await self.send(
            Error(
                session_id=self.session_id,
                code=code,
                message=message,
                retryable=retryable,
            ).model_dump(mode="json", exclude_none=True)
        )

    async def asr_status_changed(self, status: str) -> None:
        await self.send(
            {
                "type": "asr_status",
                "session_id": self.session_id,
                "status": status,
            }
        )
        if (
            status == "ready"
            and self._retry_finals
            and not self.closed
            and self.state not in ("paused", "stopped")
            and not self.scheduler.draining
        ):
            async with self._retry_lock:
                if self._retry_task is None or self._retry_task.done():
                    self._retry_task = asyncio.create_task(
                        self._retry_after_recovery(), name=f"asr-retry-{self.session_id}"
                    )

    async def initialize(self, hello: Hello) -> None:
        """Новая сессия. Возобновление идёт через resume_connection (app.py)."""
        await self.send(self._hello_ack(resumed=False))
        await self.asr_status_changed(self.asr.status)

    async def resume_connection(self, hello: Hello) -> None:
        """Возобновление по hello с прежним session_id (задача 11, протокол §1.2).

        hello_ack с тем же session_id, features с resume и текущим ack_seq; затем
        asr_status и повтор терминальных событий ответов, которые клиент мог не
        получить. Дельты не повторяются. Досланные кадры принимает handle_audio:
        дубликаты по seq отбрасываются, дыра перед первым кадром — событие gap.
        """
        self._resume_pending = {"mic", "remote"}
        since = (self.detached_at if self.detached_at is not None else time.monotonic())
        self.detached_at = None
        await self.send(self._hello_ack(resumed=True))
        await self.asr_status_changed(self.asr.status)
        # Сначала транскрипты: не доставленные клиенту и отправленные за окно до
        # обрыва (тихий обрыв), в порядке подготовки; затем терминалы ответов.
        # Копия и очистка до отправки: повтор снова запомнит финал с новым временем,
        # неудавшаяся отправка сохранит его как недоставленный.
        horizon = since - self.replay_margin_s
        pending = [
            message for moment, message, delivered in self._recent_finals
            if not delivered or moment >= horizon
        ]
        self._recent_finals.clear()
        for event in pending:
            await self.send(event)
        if self.answers is not None:
            for event in self.answers.recent_terminals(horizon):
                await self.send(event)
        ack = self.sequences.ack()
        # Только числа: сколько кадров клиент отправил, но сервер не получил.
        in_flight = {}
        if hello.resume is not None:
            for source in ("mic", "remote"):
                sent = getattr(hello.resume, f"{source}_seq")
                last = self.sequences.last.get(source)
                if sent is not None:
                    ahead = (sent - last) & MASK32 if last is not None else sent + 1
                    in_flight[source] = ahead if ahead < 2**31 else 0
        logger.info(
            "Сессия возобновлена: id=%s состояние=%s ack=%s не_дошло_кадров=%s",
            self.session_id,
            self.state,
            ack.model_dump(exclude_none=True) if ack else "-",
            in_flight or "-",
        )

    async def handle_text(self, raw: str) -> ClientMessageType | None:
        try:
            data = json.loads(raw)
            message = CLIENT_MESSAGE_ADAPTER.validate_python(data)
        except (json.JSONDecodeError, ValidationError, UnicodeDecodeError):
            await self.send_error("bad_message", "Некорректное сообщение протокола", retryable=False)
            return None
        if isinstance(message, Ping):
            pong_data = {
                "type": "pong",
                "session_id": self.session_id,
                "ping_id": message.ping_id,
            }
            ack = self.sequences.ack()
            if ack is not None:
                pong_data["ack_seq"] = ack.model_dump(exclude_none=True)
            pong = Pong.model_validate(pong_data)
            await self.send(pong.model_dump(mode="json", exclude_none=True))
            return message
        if isinstance(message, Hello):
            await self.send_error("invalid_state", "Соединение уже инициализировано", retryable=False)
            return message
        if message.session_id != self.session_id:
            await self.send_error("unknown_session", "Неизвестная сессия", retryable=False)
            return message
        if isinstance(message, Start):
            if self.state != "idle":
                await self.send_error("invalid_state", "start допустим только из idle", retryable=False)
            else:
                self.state = "active"
            return message
        if isinstance(message, Pause):
            if self.state != "active":
                await self.send_error("invalid_state", "pause допустим только из active", retryable=False)
            else:
                self.state = "paused"
                self._pause_drained = False
                self._pause_completed.clear()
                self._pause_task = asyncio.create_task(
                    self.flush_audio(), name=f"pause-{self.session_id}"
                )
            return message
        if isinstance(message, SetOutputs):
            if self.state not in ("idle", "active", "paused"):
                await self.send_error("invalid_state", "Сессия остановлена", retryable=False)
            elif self.answers is not None:
                await self.answers.set_outputs(message)
            return message
        if isinstance(message, Resume):
            if self.state != "paused":
                await self.send_error("invalid_state", "resume допустим только из paused", retryable=False)
            else:
                try:
                    await asyncio.wait_for(
                        self._pause_completed.wait(),
                        timeout=self.settings.pause_drain_timeout_s,
                    )
                except TimeoutError:
                    await self.send_error(
                        "asr_unavailable", "Финалы ещё обрабатываются", retryable=True
                    )
                    return message
                if not self._pause_drained:
                    await self.send_error(
                        "asr_unavailable", "Финалы ещё обрабатываются", retryable=True
                    )
                    return message
                self.scheduler.resume()
                self.state = "active"
            return message
        if isinstance(message, Stop):
            if self.state == "stopped":
                await self.send_error("invalid_state", "Сессия уже остановлена", retryable=False)
            else:
                # Отмена stop: новых ASR/LLM-запросов нет, close отменяет активные потоки.
                if self.answers is not None:
                    await self.answers.cancel_active(reason="stop", emit=True)
                self.state = "stopped"
            return message
        if isinstance(message, RequestAnswer):
            if self.state not in ("active", "paused"):
                await self.send_error("invalid_state", "request_answer допустим в active/paused", retryable=False)
            elif self.answers is None:
                await self.send_error("llm_unavailable", "Модель ответа не настроена", retryable=True)
            else:
                await self.answers.handle(message)
            return message
        if isinstance(message, RetrySearch):
            if self.state not in ("active", "paused"):
                await self.send_error("invalid_state", "Поиск недоступен в этом состоянии", retryable=False)
            elif self.answers is None:
                await self.send_error("search_unavailable", "Поиск не настроен", retryable=True)
            else:
                await self.answers.retry_search(message)
            return message
        await self.send_error(
            "invalid_state", "Запрошенная возможность ещё не реализована", retryable=False
        )
        return message

    async def handle_audio(self, raw: bytes) -> None:
        # Возобновление с нового сокета может вытеснить подключение, пока его обработчик
        # ещё внутри этого вызова: кадр старого сокета и первые кадры нового допустимы
        # одновременно. Это безопасно: дубликаты по seq отбрасывает SequenceTracker,
        # а старый обработчик выходит из цикла сразу после этого вызова.
        if self.scheduler.draining:
            await self.send_error("invalid_state", "Завершаются ранее принятые финалы", retryable=True)
            return
        if self.state != "active":
            await self.send_error("invalid_state", "Аудио принимается только в active", retryable=False)
            return
        try:
            frame = unpack_audio_frame(raw)
        except (TypeError, ValueError):
            await self.send_error("audio_format", "Некорректный аудиокадр", retryable=False)
            return
        if len(frame.pcm) != self.settings.frame_ms * 32:
            await self.send_error("audio_format", "Длительность кадра не совпадает с hello_ack", retryable=False)
            return
        if frame.source in self._resume_pending:
            # Досылка после обрыва: старые кадры — дубликаты; первый новый кадр
            # показывает, есть ли дыра (клиент не смог дослать — буфер истёк).
            if self.sequences.is_duplicate(frame):
                self.sequences.duplicates += 1
                return
            self._resume_pending.discard(frame.source)
            await self._declare_resume_gap(frame)
        accepted, missing = self.sequences.accept(frame)
        if not accepted:
            return
        if missing:
            logger.info(
                "Пропуск аудио: канал=%s кадров=%d", frame.source, missing
            )
            await self.send_error("audio_gap", "Обнаружен пропуск аудиокадров", retryable=False)
        await self.channels[frame.source].process(frame)

    async def _declare_resume_gap(self, frame: AudioFrame) -> None:
        """Первый новый кадр канала после возобновления: если перед ним дыра — gap."""
        source = frame.source
        last = self.sequences.last.get(source)
        expected = 0 if last is None else (last + 1) & MASK32
        if frame.seq == expected:
            return
        last_time = self.sequences.last_time.get(source)
        frame_us = self.settings.frame_ms * 1000
        t_start = 0 if last_time is None else last_time + frame_us
        t_end = frame.capture_time_us
        # Речь до дыры не должна склеиться с речью после неё.
        channel = self.channels[source]
        await channel.flush()
        channel.pending.clear()
        channel.vad.reset()
        self.sequences.rebase(source, frame.seq)
        if t_end <= t_start:
            return
        await self.send(
            Gap(
                session_id=self.session_id,
                source=source,
                t_start=t_start,
                t_end=t_end,
                reason="buffer_expired",
            ).model_dump(mode="json", exclude_none=True)
        )
        self._add_gap_mark(t_start, t_end)
        logger.info(
            "Пропуск аудио после возобновления: канал=%s длительность_с=%.1f",
            source,
            (t_end - t_start) / 1_000_000,
        )

    def _add_gap_mark(self, t_start: int, t_end: int) -> None:
        """Отметка «[пропуск N с]» в контексте; один обрыв двух каналов — одна отметка."""
        if any(
            item.source == GAP_SOURCE and item.t_start < t_end and t_start < item.t_end
            for item in self.context.items
        ):
            return
        self._gap_counter += 1
        seconds = max(1, round((t_end - t_start) / 1_000_000))
        self.context.add(
            FinalUtterance(
                f"gap_{self._gap_counter:08d}",
                GAP_SOURCE,
                f"[пропуск {seconds} с]",
                t_start,
                t_end,
            )
        )
        if self.summary is not None:
            self.summary.poke()

    async def finalize_segment(self, channel: AudioChannel, segment: SpeechSegment) -> None:
        if channel.source == "remote":
            # Пробуждаем ожидание hotkey: далее оно увидит ASR-финал в _inflight.
            self._remote_final_changed.set()
        utterance_id = channel.utterance_id or channel._id()
        channel.final_submitted.add(utterance_id)
        channel.utterance_id = None
        if not segment.pcm or segment.t_end <= segment.t_start:
            return
        if channel.source == "remote":
            # Задача 19.1: интервал речи собеседника нужен и тогда, когда ASR вернёт
            # пустой текст (реплики в контексте не будет).
            self._remote_speech.append((segment.t_start, segment.t_end))
        priority = FINAL_REMOTE if channel.source == "remote" else FINAL_MIC
        job = AsrJob(
            priority=priority,
            utterance_id=utterance_id,
            source=channel.source,
            kind="final",
            pcm=segment.pcm,
            t_start=segment.t_start,
            t_end=segment.t_end,
            submitted_at=time.monotonic(),
        )
        if not self._submit_final(job):
            await self.send_error("rate_limited", "Очередь распознавания переполнена", retryable=True)
            logger.warning("Финал отклонён: очередь ASR ограничена")
            return
        logger.info(
            "Финал поставлен в ASR: id=%s канал=%s аудио_мс=%d принудительно=%s",
            utterance_id,
            channel.source,
            len(segment.pcm) // 32,
            segment.forced,
        )

    def _submit_final(self, job: AsrJob) -> bool:
        if job.utterance_id in self._finalized_ids or job.utterance_id in self._inflight:
            return True
        if not self.scheduler.submit(job):
            return False
        self._inflight.add(job.utterance_id)
        self._completed_finals[job.utterance_id] = asyncio.Event()
        previous_id = self._last_final.get(job.source)
        if previous_id is not None:
            self._previous_final[job.utterance_id] = previous_id
        self._last_final[job.source] = job.utterance_id
        self._trim_finals()
        return True

    def _trim_finals(self) -> None:
        """Учёт порядка финалов хранит последние реплики; незавершённые не удаляются."""
        completed = self._completed_finals
        while len(completed) > RECENT_IDS_LIMIT:
            oldest = next(iter(completed))
            if not completed[oldest].is_set():
                break
            del completed[oldest]
            self._previous_final.pop(oldest, None)

    def _remember_failed_final(self, job: AsrJob) -> None:
        """Сохраняет финал с метаданными не более 30 с; ID не дублируется."""
        if job.utterance_id in self._finalized_ids or job.utterance_id in self._retry_ids:
            return
        now = time.monotonic()
        self._retry_finals.append(
            RetryFinal(job, now + self.settings.max_audio_buffer_s)
        )
        self._retry_ids.add(job.utterance_id)
        self._retry_pcm_bytes += len(job.pcm)
        self._prune_retries(now)

    def _prune_retries(self, now: float) -> None:
        max_bytes = self.settings.max_audio_buffer_s * 32_000
        while self._retry_finals and (
            self._retry_finals[0].expires_at <= now or self._retry_pcm_bytes > max_bytes
        ):
            expired = self._retry_finals.popleft()
            self._retry_pcm_bytes -= len(expired.job.pcm)
            self._retry_ids.discard(expired.job.utterance_id)
            logger.warning("Финал вытеснен из ограниченного retry-буфера: id=%s", expired.job.utterance_id)

    async def _retry_after_recovery(self) -> None:
        """После ready повторяет сохранённые финалы один раз, без параллельных дублей."""
        while self._retry_finals and not self.closed and self.state != "stopped":
            self._prune_retries(time.monotonic())
            if not self._retry_finals:
                break
            pending = self._retry_finals.popleft()
            self._retry_pcm_bytes -= len(pending.job.pcm)
            job = pending.job
            if job.utterance_id in self._finalized_ids or job.utterance_id in self._inflight:
                continue
            job.submitted_at = time.monotonic()
            if not self._submit_final(job):
                self._retry_finals.appendleft(pending)
                self._retry_pcm_bytes += len(job.pcm)
                break
            # Ждём только отправку этой реплики; receive loop здесь не участвует.
            completed = self._completed_finals.get(job.utterance_id)
            if completed is not None:
                await completed.wait()
        await self.scheduler.wait_idle()

    def _release_final(self, job: AsrJob) -> None:
        if job.kind != "final":
            return
        self._inflight.discard(job.utterance_id)
        if job.source == "remote":
            # Пустой/неуспешный финал тоже меняет состояние ожидания hotkey.
            self._remote_final_changed.set()
        completed = self._completed_finals.get(job.utterance_id)
        if completed is not None:
            completed.set()

    async def _execute_job(self, job: AsrJob) -> None:
        if self.closed or self.state == "stopped":
            self._release_final(job)
            return
        channel = self.channels[job.source]
        if job.kind == "partial" and job.utterance_id in channel.final_submitted:
            return
        try:
            if job.kind == "final":
                previous_id = self._previous_final.get(job.utterance_id)
                previous_event = self._completed_finals.get(previous_id) if previous_id else None
                if previous_event is not None and previous_id != job.utterance_id:
                    await previous_event.wait()
                    if self.closed or self.state == "stopped":
                        return
            if job.kind == "final" and job.source == "remote":
                # До context.add/признания пустого/неуспешного финала hotkey
                # не должен собрать вопрос без этой реплики, даже если send ждёт.
                self._pending_remote_context.add(job.utterance_id)
            try:
                text = await self.asr.transcribe(pcm_to_wav(job.pcm))
            except asyncio.CancelledError:
                if job.kind == "final" and job.source == "remote":
                    self._pending_remote_context.discard(job.utterance_id)
                    self._remote_final_changed.set()
                raise
            except Exception:
                if self.closed or self.state == "stopped":
                    return
                logger.warning(
                    "ASR не выполнил задание после повтора: id=%s тип=%s задержка_мс=%d",
                    job.utterance_id,
                    job.kind,
                    round((time.monotonic() - job.submitted_at) * 1000),
                )
                if job.kind == "final":
                    self._remember_failed_final(job)
                await self.send_error(
                    "asr_unavailable", "Распознаватель недоступен", retryable=True
                )
                return
            finally:
                if job.kind == "partial":
                    # Старый черновик не меняет draft_inflight новой реплики.
                    if channel.utterance_id == job.utterance_id:
                        channel.vad.draft_inflight = False
        finally:
            self._release_final(job)
            if job.kind == "final" and job.source == "remote":
                if "text" not in locals() or not text:
                    self._pending_remote_context.discard(job.utterance_id)
                self._remote_final_changed.set()
        if self.closed or self.state == "stopped":
            if job.kind == "final" and job.source == "remote":
                self._pending_remote_context.discard(job.utterance_id)
            return
        if job.kind == "partial" and job.utterance_id in channel.final_submitted:
            return
        if job.kind == "final" and job.utterance_id in self._finalized_ids:
            return
        if not text:
            if job.kind == "final":
                self._finalized_ids.add(job.utterance_id)
                self._retry_ids.discard(job.utterance_id)
                self._retry_finals = deque(
                    item for item in self._retry_finals
                    if item.job.utterance_id != job.utterance_id
                )
                self._retry_pcm_bytes = sum(
                    len(item.job.pcm) for item in self._retry_finals
                )
            logger.info("Пустой результат ASR: id=%s тип=%s", job.utterance_id, job.kind)
            return
        model = (
            TranscriptPartial if job.kind == "partial" else TranscriptFinal
        )(
            session_id=self.session_id,
            source=job.source,
            utterance_id=job.utterance_id,
            text=text,
            t_start=job.t_start,
            t_end=job.t_end,
        )
        await self.send(model.model_dump(mode="json", exclude_none=True))
        if job.kind == "final":
            self._finalized_ids.add(job.utterance_id)
            self._retry_ids.discard(job.utterance_id)
            retained = [
                item for item in self._retry_finals if item.job.utterance_id == job.utterance_id
            ]
            if retained:
                self._retry_finals = deque(
                    item for item in self._retry_finals if item.job.utterance_id != job.utterance_id
                )
                self._retry_pcm_bytes -= sum(len(item.job.pcm) for item in retained)
            self.context.add(
                FinalUtterance(
                    job.utterance_id,
                    job.source,
                    text,
                    job.t_start,
                    job.t_end,
                )
            )
            if self.summary is not None:
                self.summary.poke()
            if job.source == "remote":
                self._pending_remote_context.discard(job.utterance_id)
                self._remote_final_changed.set()
                if self.answers is not None and self.state in ("active", "paused"):
                    await self.answers.handle_auto_final(job.utterance_id)
            logger.info(
                "Финальный транскрипт готов: id=%s канал=%s задержка_мс=%d",
                job.utterance_id,
                job.source,
                round((time.monotonic() - job.submitted_at) * 1000),
            )

    async def flush_audio(self) -> None:
        try:
            for channel in self.channels.values():
                await channel.flush()
            completed = await self.scheduler.drain(
                timeout=self.settings.pause_drain_timeout_s
            )
            self._pause_drained = completed
            if not completed:
                logger.warning("Фоновое ожидание финалов pause ограничено тайм-аутом")
                self._drain_monitor = asyncio.create_task(
                    self._finish_pause_when_idle(), name=f"pause-monitor-{self.session_id}"
                )
        finally:
            self._pause_completed.set()

    async def _finish_pause_when_idle(self) -> None:
        """Даёт resume дождаться фактического конца ASR после истекшего ожидания."""
        await self.scheduler.wait_idle()
        self._pause_drained = True
        self._pause_completed.set()

    async def close(self) -> None:
        if self.closed:
            return
        self.closed = True
        self.connection = None
        self._remote_final_changed.set()
        if self.answers is not None:
            await self.answers.close(reason="stop")
        for completed in self._completed_finals.values():
            completed.set()
        if self.summary is not None:
            await self.summary.close()
        if self._pause_task is not None:
            self._pause_task.cancel()
        if self._retry_task is not None:
            self._retry_task.cancel()
        if self._drain_monitor is not None:
            self._drain_monitor.cancel()
        tasks = [
            task
            for task in (self._pause_task, self._retry_task, self._drain_monitor)
            if task is not None
        ]
        if tasks:
            await asyncio.gather(*tasks, return_exceptions=True)
        await self.scheduler.close(discard=True)
        for channel in self.channels.values():
            channel.clear()
        self.context.clear()
        self.sequences.last.clear()
        self.sequences.last_time.clear()
        self.sequences.contiguous.clear()
        self._remote_speech.clear()
        self._recent_finals.clear()
        self._retry_finals.clear()
        self._retry_pcm_bytes = 0
        self._retry_ids.clear()
        self._inflight.clear()
        self._pending_remote_context.clear()
        self._completed_finals.clear()
        self._previous_final.clear()
        self._last_final.clear()
        self._finalized_ids.clear()
        logger.info("Состояние сессии удалено: id=%s", self.session_id)
