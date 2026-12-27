"""Потоковый Silero VAD на ONNX Runtime, без torch.

Каждый канал владеет независимым экземпляром: скрытое состояние рекуррентной
модели, PCM текущей реплики и границы пауз нельзя разделять между каналами.
"""

from __future__ import annotations

import asyncio
from collections import deque
from dataclasses import dataclass
from pathlib import Path

import numpy as np
import onnxruntime as ort

from .protocol import SAMPLE_RATE

WINDOW_SAMPLES = 512


@dataclass(slots=True)
class SpeechSegment:
    pcm: bytes
    t_start: int
    t_end: int
    forced: bool = False


class SileroOnnx:
    """Минимальная обёртка официального ONNX-интерфейса Silero."""

    def __init__(self, model_path: Path) -> None:
        options = ort.SessionOptions()
        options.inter_op_num_threads = 1
        options.intra_op_num_threads = 1
        self._session = ort.InferenceSession(
            str(model_path), sess_options=options, providers=["CPUExecutionProvider"]
        )
        self.reset()

    def reset(self) -> None:
        self._state = np.zeros((2, 1, 128), dtype=np.float32)
        self._context = np.zeros((1, 64), dtype=np.float32)

    def probability(self, pcm: bytes) -> float:
        samples = np.frombuffer(pcm, dtype="<i2").astype(np.float32) / 32768.0
        if len(samples) != WINDOW_SAMPLES:
            raise ValueError("окно Silero при 16 кГц должно содержать 512 сэмплов")
        window = samples.reshape(1, -1)
        model_input = np.concatenate((self._context, window), axis=1)
        output, state = self._session.run(
            None,
            {
                "input": model_input,
                "state": self._state,
                "sr": np.array(SAMPLE_RATE, dtype=np.int64),
            },
        )
        self._state = state
        self._context = model_input[:, -64:]
        return float(output.reshape(-1)[0])


class ChannelVad:
    """Накопление речи и финал после настроенной паузы."""

    def __init__(
        self,
        model: SileroOnnx,
        *,
        threshold: float = 0.5,
        pause_ms: int = 700,
        min_speech_ms: int = 100,
        split_pause_ms: int = 100,
        max_utterance_s: float = 12.0,
        overlap_ms: int = 200,
        preroll_ms: int = 200,
        padding_ms: int = 150,
    ) -> None:
        self.model = model
        self.threshold = threshold
        self.neg_threshold = max(threshold - 0.15, 0.01)
        self.pause_samples = SAMPLE_RATE * pause_ms // 1000
        self.min_speech_samples = SAMPLE_RATE * min_speech_ms // 1000
        self.split_pause_samples = SAMPLE_RATE * split_pause_ms // 1000
        self.max_samples = int(SAMPLE_RATE * max_utterance_s)
        self.pcm_limit = self.max_samples + WINDOW_SAMPLES * 2
        self.overlap_samples = SAMPLE_RATE * overlap_ms // 1000
        self.preroll_samples = SAMPLE_RATE * preroll_ms // 1000
        self.pre_roll_us = preroll_ms * 1000
        self.padding_us = padding_ms * 1000
        self.reset()

    def reset(self) -> None:
        self.model.reset()
        self._chunks: list[bytes] = []
        self._samples = 0
        self._speech_samples = 0
        self._padding_us = self.padding_us
        self._first_speech_samples: int | None = None
        self._preroll: deque[bytes] = deque()
        self._preroll_size = 0
        self._start_us: int | None = None
        self._speech_end_us = 0
        self._speech_start_us: int | None = None
        self._silence_start_us: int | None = None
        self._last_pause: tuple[int, int] | None = None
        self._pause_start_us: int | None = None
        self._next_start_us: int | None = None
        self._current_us = 0
        self.last_draft_at: float | None = None
        self.draft_inflight = False

    @property
    def active(self) -> bool:
        return self._start_us is not None

    @property
    def t_start(self) -> int | None:
        return self._speech_start_us if self.active else self._start_us

    @property
    def t_end(self) -> int:
        return self._speech_end_us if self.active else self._current_us

    @property
    def pcm(self) -> bytes:
        return b"".join(self._chunks)

    @staticmethod
    def _speech_duration_samples(segment: SpeechSegment) -> int:
        """Длительность протокольной речи, без служебных PCM pre-roll/padding."""
        return max(0, (segment.t_end - segment.t_start) * SAMPLE_RATE // 1_000_000)

    def _emit(
        self,
        end_us: int,
        *,
        forced: bool,
        next_start_us: int,
        speech_samples: int | None = None,
    ) -> SpeechSegment:
        """PCM включает pre-roll/padding, а границы события — только речь."""
        assert self._start_us is not None
        pcm = self.pcm
        speech_start_us = (
            self._speech_start_us if self._speech_start_us is not None else self._start_us
        )
        if speech_samples is None:
            speech_samples = min(
                self._samples,
                self._speech_samples
                + (
                    end_us
                    - self._speech_end_us
                    + speech_start_us
                    - self._start_us
                    + self._padding_us
                )
                * SAMPLE_RATE
                // 1_000_000,
            )
        speech_samples = max(0, min(speech_samples, self._samples))
        if end_us == self._speech_end_us:
            speech_samples = min(
                self._samples,
                self._speech_samples
                + (
                    self._padding_us * SAMPLE_RATE + 1_000_000 - 1
                )
                // 1_000_000,
            )
        first_speech_samples = self._first_speech_samples or self._speech_samples
        pre_roll_samples = min(
            first_speech_samples,
            (speech_start_us - self._start_us + self.pre_roll_us)
            * SAMPLE_RATE
            // 1_000_000,
        ) if self.pre_roll_us else first_speech_samples
        speech_start_sample = max(0, first_speech_samples - pre_roll_samples)
        segment = SpeechSegment(
            pcm[speech_start_sample * 2 : speech_samples * 2], speech_start_us, end_us, forced
        )
        available_end_us = self._current_us
        next_start_us = max(next_start_us, self._start_us)
        tail = b""
        if forced:
            # Перекрытие принудительного разреза задаёт вызывающий код.
            pass
        elif next_start_us < available_end_us:
            # После тишины сохраняем её конец как pre-roll следующей реплики.
            tail_sample = min(
                self._samples,
                max(
                    self._samples - self.preroll_samples,
                    (next_start_us - self._start_us) * SAMPLE_RATE // 1_000_000,
                ),
            )
            tail = pcm[tail_sample * 2 :]
        self._chunks.clear()
        self._samples = 0
        self._speech_samples = 0
        self._padding_us = self.padding_us
        self._first_speech_samples: int | None = None
        self._preroll.clear()
        self._preroll_size = 0
        self._start_us = None
        self._speech_start_us = None
        self._silence_start_us = None
        self._last_pause = None
        self._pause_start_us = None
        self._next_start_us = next_start_us
        self.last_draft_at = None
        self.draft_inflight = False
        if tail:
            self._chunks.append(tail)
            self._samples = len(tail) // 2
            self._speech_samples = self._samples
            self._start_us = next_start_us
            self._speech_end_us = available_end_us
        return segment

    def process(
        self, pcm: bytes, capture_time_us: int, probability: float | None = None
    ) -> list[SpeechSegment]:
        """Обрабатывает ровно одно окно 32 мс; возвращает 0–2 готовых фрагмента."""
        if len(pcm) != WINDOW_SAMPLES * 2:
            raise ValueError("VAD принимает окна по 512 сэмплов PCM16")
        if probability is None:
            probability = self.model.probability(pcm)
        self._current_us = capture_time_us + len(pcm) * 1_000_000 // 2 // SAMPLE_RATE
        speech = probability >= self.threshold
        silence = probability < self.neg_threshold
        emitted: list[SpeechSegment] = []

        if not self.active:
            if self._samples and not speech:
                # Тишина после финала — только pre-roll следующей фразы.
                self._next_start_us = self._current_us
                return emitted
            if self._samples:
                self._start_us = min(
                    capture_time_us,
                    self._next_start_us
                    if self._next_start_us is not None
                    else capture_time_us,
                )
            elif speech:
                preroll_start_us = capture_time_us - self._preroll_size * 62_500
                self._start_us = max(0, preroll_start_us)
                self._chunks = list(self._preroll)
                self._samples = len(self._preroll) * WINDOW_SAMPLES
                self._speech_samples = self._samples
                self._speech_end_us = self._current_us
            else:
                self._preroll.append(pcm)
                self._preroll_size += WINDOW_SAMPLES
                while self._preroll_size > self.preroll_samples:
                    self._preroll_size -= WINDOW_SAMPLES
                    self._preroll.popleft()
                self._next_start_us = self._current_us
                return emitted

        self._chunks.append(pcm)
        self._samples += WINDOW_SAMPLES
        if speech:
            if self._first_speech_samples is None:
                self._first_speech_samples = self._samples
                self._speech_start_us = capture_time_us
            self._speech_end_us = self._current_us
            self._speech_samples = self._samples
            self._silence_start_us = None
            self._pause_start_us = None
        elif silence:
            if self._silence_start_us is None:
                self._silence_start_us = capture_time_us
            if self._pause_start_us is None:
                self._pause_start_us = capture_time_us
            silence_duration = self._current_us - self._silence_start_us
            pause_duration = self._current_us - self._pause_start_us
            if silence_duration * SAMPLE_RATE // 1_000_000 >= self.split_pause_samples:
                self._last_pause = (self._silence_start_us, self._current_us)
            if pause_duration >= self.pause_samples * 1_000_000 // SAMPLE_RATE:
                segment = self._emit(
                    self._silence_start_us,
                    forced=False,
                    next_start_us=self._current_us,
                )
                if self._speech_duration_samples(segment) >= self.min_speech_samples:
                    emitted.append(segment)
                self._next_start_us = self._current_us
                return emitted

        if (
            self._samples >= self.max_samples
            and self._speech_end_us - self._start_us >= self.max_samples * 1_000_000 // SAMPLE_RATE
        ):
            segment = self._split_long(capture_time_us)
            if self._speech_duration_samples(segment) >= self.min_speech_samples:
                emitted.append(segment)
        return emitted

    def _split_long(self, current_us: int) -> SpeechSegment:
        assert self._start_us is not None
        if self._last_pause is not None:
            pause_start, pause_end = self._last_pause
            if pause_start > self._start_us:
                pcm = self.pcm
                tail_sample = max(
                    0,
                    min(
                        self._samples,
                        (pause_end - self._start_us) * SAMPLE_RATE // 1_000_000
                        - self.overlap_samples,
                    ),
                )
                tail = pcm[tail_sample * 2 :]
                segment = self._emit(
                    pause_start,
                    forced=True,
                    next_start_us=max(
                        pause_start,
                        pause_end - self.overlap_samples * 1_000_000 // SAMPLE_RATE,
                    ),
                    speech_samples=(
                        self._speech_samples
                        + (pause_start - self._speech_end_us + self._padding_us)
                        * SAMPLE_RATE
                        // 1_000_000
                    ),
                )
                if tail:
                    self._chunks.append(tail)
                    self._samples = len(tail) // 2
                    self._speech_samples = 0
                    self._first_speech_samples = self._samples
                    self._start_us = self._next_start_us
                    self._speech_start_us = self._next_start_us
                    self._speech_end_us = pause_end
                return segment
        # Нет подходящей паузы: сохраняем хвост с перекрытием в новой реплике.
        overlap_bytes = min(self.overlap_samples * 2, self._samples * 2)
        tail = self.pcm[-overlap_bytes:] if overlap_bytes else b""
        overlap_us = overlap_bytes * 500_000 // SAMPLE_RATE
        segment = self._emit(
            self._current_us,
            forced=True,
            next_start_us=max(self._start_us + 1, self._current_us - overlap_us),
        )
        if tail:
            self._chunks.append(tail)
            self._samples = len(tail) // 2
            self._speech_samples = self._samples
            self._first_speech_samples = self._samples
            self._start_us = segment.t_end - len(tail) * 1_000_000 // 2 // SAMPLE_RATE
            self._speech_start_us = self._start_us
            self._speech_end_us = current_us
        return segment

    def draft_pcm(self) -> bytes:
        if self._first_speech_samples is None:
            return b""
        # Черновик начинается не позже 200 мс до первого речевого окна,
        # но не содержит всю паузу, оставленную как pre-roll следующей фразы.
        first = self._first_speech_samples
        start = max(0, first - self.preroll_samples)
        return b"".join(self._chunks)[start * 2 :]

    def flush(self) -> SpeechSegment | None:
        """pause/stop/закрытие: финализирует уже принятую речь без ожидания паузы."""
        if not self.active:
            return None
        speech_samples = self._speech_samples
        if not speech_samples:
            speech_samples = min(
                self._samples,
                self._padding_us * SAMPLE_RATE // 1_000_000
                + (self._speech_end_us - self._start_us) * SAMPLE_RATE // 1_000_000,
            )
        segment = self._emit(
            self._speech_end_us,
            forced=False,
            next_start_us=self._current_us,
            speech_samples=speech_samples,
        )
        if self._speech_duration_samples(segment) < self.min_speech_samples:
            return None
        return segment


async def run_vad(model: SileroOnnx, pcm: bytes) -> float:
    """ONNX синхронен: короткий вызов не блокирует event loop."""
    return await asyncio.to_thread(model.probability, pcm)
