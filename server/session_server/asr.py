"""Асинхронный клиент GigaAM; аудио и текст не журналируются и не сохраняются."""

from __future__ import annotations

import asyncio
import logging
import time
from collections.abc import Awaitable, Callable
from typing import Protocol

import httpx

from .audio import pcm_to_wav

logger = logging.getLogger(__name__)
AsrState = str
StatusListener = Callable[[AsrState], Awaitable[None]]


class AsrError(Exception):
    """Безопасная ошибка вызова без содержимого ответа распознавателя."""


class Transcriber(Protocol):
    async def transcribe(self, wav: bytes) -> str: ...


class GigaAmClient:
    """OpenAI-совместимый POST с тайм-аутом; повтор выполняет планировщик."""

    def __init__(
        self,
        base_url: str,
        model: str,
        timeout_s: float,
        http_client: httpx.AsyncClient | None = None,
    ) -> None:
        self._base_url = base_url.rstrip("/")
        self._model = model
        self._http = http_client or httpx.AsyncClient(timeout=timeout_s)
        self._owns_http = http_client is None

    async def transcribe(self, wav: bytes) -> str:
        try:
            response = await self._http.post(
                f"{self._base_url}/v1/audio/transcriptions",
                data={"model": self._model},
                files={"file": ("audio.wav", wav, "audio/wav")},
            )
            response.raise_for_status()
            body = response.json()
        except (httpx.HTTPError, ValueError) as exc:
            raise AsrError(type(exc).__name__) from exc
        text = body.get("text") if isinstance(body, dict) else None
        if not isinstance(text, str):
            raise AsrError("ответ ASR не содержит строку text")
        return text.strip()

    async def health(self) -> bool:
        try:
            response = await self._http.get(f"{self._base_url}/health")
            return response.status_code == 200
        except httpx.HTTPError:
            return False

    async def close(self) -> None:
        if self._owns_http:
            await self._http.aclose()


class AsrService:
    """Единый статус ASR для приложения и активных WebSocket-сессий."""

    def __init__(
        self,
        client: GigaAmClient,
        *,
        health_interval_s: float = 30.0,
    ) -> None:
        self.client = client
        self.health_interval_s = health_interval_s
        self.status: AsrState = "starting"
        self._listeners: set[StatusListener] = set()
        self._health_task: asyncio.Task | None = None
        self._closed = False

    def subscribe(self, listener: StatusListener) -> None:
        self._listeners.add(listener)

    def unsubscribe(self, listener: StatusListener) -> None:
        self._listeners.discard(listener)

    async def _set_status(self, status: AsrState) -> None:
        if status == self.status:
            return
        self.status = status
        logger.info("Состояние ASR изменилось: %s", status)
        for listener in tuple(self._listeners):
            try:
                await asyncio.wait_for(listener(status), timeout=1.0)
            except Exception:  # закрытый/зависший WS не останавливает мониторинг
                logger.debug("Не удалось уведомить сессию о статусе ASR")

    async def start(self) -> None:
        """Ровно один короткий прогрев на запуск приложения, без retry/нагрузки."""
        await self._set_status("starting")
        # 64 мс тишины: короткий валидный WAV, содержимого разговора нет.
        warmup_wav = pcm_to_wav(b"\x00\x00" * 1024)
        try:
            await self.client.transcribe(warmup_wav)
        except Exception:
            logger.warning("Прогрев ASR не удался")
        healthy = await self.client.health()
        await self._set_status("ready" if healthy else "unavailable")
        self._health_task = asyncio.create_task(self._health_loop(), name="asr-health")

    async def _health_loop(self) -> None:
        while True:
            await asyncio.sleep(self.health_interval_s)
            healthy = await self.client.health()
            if healthy:
                await self._set_status("ready")
            else:
                await self._set_status("unavailable")

    async def transcribe_once(self, wav: bytes) -> str:
        return await self.client.transcribe(wav)

    async def transcribe(self, wav: bytes) -> str:
        """Не более двух попыток: исходный запрос и один повтор."""
        last_error: Exception | None = None
        for attempt in range(2):
            started = time.monotonic()
            try:
                text = await self.transcribe_once(wav)
            except asyncio.CancelledError:
                raise
            except Exception as exc:
                last_error = exc
                logger.warning(
                    "Ошибка ASR: попытка=%d класс=%s", attempt + 1, type(exc).__name__
                )
                await self._set_status("degraded" if attempt == 0 else "unavailable")
                if attempt == 0:
                    continue
            else:
                logger.info(
                    "ASR-запрос завершён: попытка=%d задержка_мс=%d",
                    attempt + 1,
                    round((time.monotonic() - started) * 1000),
                )
                await self._set_status("ready")
                return text
        assert last_error is not None
        raise AsrError("распознаватель недоступен после одного повтора") from last_error

    async def close(self) -> None:
        if self._closed:
            return
        self._closed = True
        if self._health_task is not None:
            self._health_task.cancel()
            await asyncio.gather(self._health_task, return_exceptions=True)
        await self.client.close()
