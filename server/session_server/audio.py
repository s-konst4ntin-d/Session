"""Ограниченные буферы PCM и упаковка WAV; записи на диск отсутствуют."""

from __future__ import annotations

import io
import wave
from collections import deque
from dataclasses import dataclass

from .protocol import BYTES_PER_SAMPLE, SAMPLE_RATE


@dataclass(slots=True)
class PcmChunk:
    pcm: bytes
    capture_time_us: int


class AudioRingBuffer:
    """Последние N секунд реальных кадров; пропуски нулями не заполняются."""

    def __init__(self, duration_s: int) -> None:
        self.max_bytes = duration_s * SAMPLE_RATE * BYTES_PER_SAMPLE
        self._chunks: deque[PcmChunk] = deque()
        self.size = 0

    def append(self, pcm: bytes, capture_time_us: int) -> None:
        self._chunks.append(PcmChunk(pcm, capture_time_us))
        self.size += len(pcm)
        while self._chunks and self.size > self.max_bytes:
            excess = self.size - self.max_bytes
            first = self._chunks[0]
            if excess >= len(first.pcm):
                self._chunks.popleft()
                self.size -= len(first.pcm)
            else:
                cut = excess - excess % BYTES_PER_SAMPLE
                if not cut:
                    break
                first.pcm = first.pcm[cut:]
                first.capture_time_us += cut * 1_000_000 // (
                    SAMPLE_RATE * BYTES_PER_SAMPLE
                )
                self.size -= cut

    def snapshot(self) -> bytes:
        return b"".join(chunk.pcm for chunk in self._chunks)

    def clear(self) -> None:
        self._chunks.clear()
        self.size = 0

    def __len__(self) -> int:
        return self.size


class PendingPcm:
    """Небольшой ограниченный буфер до следующего полного окна ONNX."""

    def __init__(self, limit: int) -> None:
        self.limit = limit
        self._data = bytearray()
        self.capture_time_us: int | None = None

    def append(self, pcm: bytes, capture_time_us: int) -> None:
        if len(self._data) + len(pcm) > self.limit:
            raise OverflowError("ожидающий PCM превысил настроенный лимит")
        if not self._data:
            self.capture_time_us = capture_time_us
        self._data.extend(pcm)

    def take(self, size: int) -> tuple[bytes, int] | None:
        if len(self._data) < size:
            return None
        assert self.capture_time_us is not None
        data = bytes(self._data[:size])
        timestamp = self.capture_time_us
        del self._data[:size]
        self.capture_time_us = timestamp + size * 1_000_000 // (
            SAMPLE_RATE * BYTES_PER_SAMPLE
        )
        if not self._data:
            self.capture_time_us = None
        return data, timestamp

    def clear(self) -> None:
        self._data.clear()
        self.capture_time_us = None

    def __len__(self) -> int:
        return len(self._data)


def pcm_to_wav(pcm: bytes) -> bytes:
    """PCM16 LE mono 16 кГц → WAV полностью в памяти."""

    output = io.BytesIO()
    with wave.open(output, "wb") as wav:
        wav.setnchannels(1)
        wav.setsampwidth(BYTES_PER_SAMPLE)
        wav.setframerate(SAMPLE_RATE)
        wav.writeframes(pcm)
    return output.getvalue()
