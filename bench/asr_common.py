"""Общие помощники скриптов замеров этапа 0.

Подпункты плана, которые закрывает модуль:
- PLAN.md «Этап 0. Нагрузка» — единый клиент к распознавателю для всех замеров;
- PLAN.md «Этап 0. Живой звук» — нормализация текста для WER/CER.

Только чистая логика и тонкие обёртки над httpx — без сетевых вызовов на
импорте, чтобы модуль можно было тестировать без сети.
"""

from __future__ import annotations

import io
import json
import statistics
import time
import wave
from dataclasses import dataclass, field
from pathlib import Path

import httpx
import numpy as np

DEFAULT_BASE_URL = "http://asr.lan:9876"
DEFAULT_MODEL = "gigaam-v3-rnnt"
DEFAULT_TIMEOUT = 120.0
SAMPLE_RATE = 16000


class AsrError(Exception):
    """Ошибка вызова распознавателя (сетевые, HTTP-ошибки и не-200 ответы)."""


class AsrHttpError(AsrError):
    """HTTP-статус не 200: сервер перегружен (503/429) или отклонил запрос (4xx)."""

    def __init__(self, status: int, body: str = "") -> None:
        self.status = status
        preview = body[:160].replace("\n", " ")
        super().__init__(f"HTTP {status}: {preview}")


def make_wav_bytes(pcm: np.ndarray, sample_rate: int = SAMPLE_RATE) -> bytes:
    """Упаковка PCM16 mono в WAV (bytes), формат для POST /v1/audio/transcriptions."""
    pcm16 = np.clip(pcm, -1.0, 1.0)
    pcm16 = (pcm16 * 32767.0).astype("<i2")
    buf = io.BytesIO()
    with wave.open(buf, "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(sample_rate)
        w.writeframes(pcm16.tobytes())
    return buf.getvalue()


@dataclass
class AsrResponse:
    """Результат одного запроса к распознавателю."""

    status: int
    text: str
    elapsed: float  # полное время запроса, с
    json_body: dict = field(default_factory=dict)


def _extract_text(body: bytes) -> str:
    """Ответ в формате OpenAI: {"text": ...}; терпим к расширениям."""
    try:
        data = json.loads(body)
    except json.JSONDecodeError:
        return ""
    if isinstance(data, dict):
        text = data.get("text", "")
        return text if isinstance(text, str) else ""
    return ""


class AsrClient:
    """Минимальный клиент POST /v1/audio/transcriptions (OpenAI-совместимый)."""

    def __init__(
        self,
        base_url: str = DEFAULT_BASE_URL,
        model: str = DEFAULT_MODEL,
        timeout: float = DEFAULT_TIMEOUT,
    ) -> None:
        self.base_url = base_url.rstrip("/")
        self.model = model
        self.timeout = timeout

    async def transcribe(
        self,
        wav: bytes,
        model: str | None = None,
        extra_fields: dict[str, str] | None = None,
        client: httpx.AsyncClient | None = None,
    ) -> AsrResponse:
        """Один запрос распознавания; поле model подставляется, extra_fields — доп. поля формы."""
        fields: dict[str, str] = {"model": model if model is not None else self.model}
        if extra_fields:
            fields.update(extra_fields)
        data = dict(fields)
        files = {"file": ("audio.wav", wav, "audio/wav")}
        own = client is None
        if own:
            client = httpx.AsyncClient(timeout=self.timeout)
        try:
            started = time.perf_counter()
            resp = await client.post(
                f"{self.base_url}/v1/audio/transcriptions", data=data, files=files
            )
            elapsed = time.perf_counter() - started
        except httpx.HTTPError as exc:
            raise AsrError(repr(exc)) from exc
        finally:
            if own:
                await client.aclose()
        if resp.status_code != 200:
            raise AsrHttpError(resp.status_code, resp.text)
        try:
            body: dict = resp.json()
        except json.JSONDecodeError:
            body = {}
        return AsrResponse(
            status=resp.status_code,
            text=_extract_text(resp.content),
            elapsed=elapsed,
            json_body=body if isinstance(body, dict) else {},
        )


def percentile(values: list[float], pct: float) -> float:
    """Линейная интерполяция перцентиля (как numpy.percentile, но без numpy-зависимости в отчётах)."""
    if not values:
        return float("nan")
    ordered = sorted(values)
    if len(ordered) == 1:
        return ordered[0]
    rank = (len(ordered) - 1) * pct / 100.0
    low = int(rank)
    high = min(low + 1, len(ordered) - 1)
    frac = rank - low
    return ordered[low] + (ordered[high] - ordered[low]) * frac


def p50(values: list[float]) -> float:
    return percentile(values, 50)


def p95(values: list[float]) -> float:
    return percentile(values, 95)


def stats(values: list[float]) -> dict[str, float]:
    """Сводка по выборке задержек: min/mean/p50/p95/max."""
    if not values:
        return {"min": float("nan"), "mean": float("nan"), "p50": float("nan"), "p95": float("nan"), "max": float("nan")}
    return {
        "min": min(values),
        "mean": statistics.fmean(values),
        "p50": p50(values),
        "p95": p95(values),
        "max": max(values),
    }
