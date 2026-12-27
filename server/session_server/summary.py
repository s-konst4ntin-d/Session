"""Фоновое резюме длинного разговора (задача 11): только в памяти сессии.

Реплики, вытесненные из окна контекста, копятся в очереди. Когда очередь
достаточно велика или резюме давно не обновлялось, отдельная задача просит
модель сжать «прошлое резюме + вытесненные реплики» в новое резюме. Задача не
блокирует ответы: ответы читают текущее резюме и во время обновления берут
прежнее. Текст резюме и реплик в журнал не попадает — только длины и время.
"""

from __future__ import annotations

import asyncio
import logging
import time
from collections import deque
from collections.abc import Callable
from typing import Protocol

from .context import FinalUtterance, format_line

logger = logging.getLogger(__name__)

# Предел очереди «на резюме»: при переполнении теряются самые старые реплики.
QUEUE_LIMIT_CHARS = 20_000
# Общий предел одного вызова резюме (поверх тайм-аутов HTTP-клиента).
CALL_TIMEOUT_S = 90.0
# После сбоя повторная попытка не раньше, чем через столько секунд.
RETRY_BACKOFF_S = 30.0


class SummaryClient(Protocol):
    async def summarize(self, previous: str, evicted: str, max_chars: int) -> str: ...


class SummaryManager:
    """Очередь вытесненных реплик и одна фоновая задача обновления резюме."""

    def __init__(
        self,
        client: SummaryClient,
        *,
        trigger_chars: int = 3000,
        interval_s: float = 300.0,
        max_chars: int = 1500,
        queue_limit: int = QUEUE_LIMIT_CHARS,
        call_timeout_s: float = CALL_TIMEOUT_S,
        retry_backoff_s: float = RETRY_BACKOFF_S,
        clock: Callable[[], float] = time.monotonic,
    ) -> None:
        self.client = client
        self.trigger_chars = trigger_chars
        self.interval_s = interval_s
        self.max_chars = max_chars
        self.queue_limit = queue_limit
        self.call_timeout_s = call_timeout_s
        self.retry_backoff_s = retry_backoff_s
        self._clock = clock
        self.text = ""
        self.updated_at: float | None = None
        self.updates_total = 0
        self.failures_total = 0
        self.dropped_chars_total = 0
        self._queue: deque[tuple[int, str]] = deque()
        self._queue_chars = 0
        self._counter = 0
        # Точка отсчёта интервала: прошлое обновление или первая вытесненная реплика.
        self._reference: float | None = None
        self._retry_after = 0.0
        self._task: asyncio.Task | None = None
        self._closed = False

    @property
    def queue_chars(self) -> int:
        return self._queue_chars

    @property
    def running(self) -> bool:
        return self._task is not None and not self._task.done()

    def get(self) -> str:
        """Текущее резюме для подсказки (пусто, пока его нет)."""
        return self.text

    def add_evicted(self, item: FinalUtterance) -> None:
        """Реплика вытеснена из окна контекста — ставится в очередь на резюме."""
        if self._closed:
            return
        line = format_line(item).strip()
        if not line:
            return
        if self._reference is None:
            self._reference = self._clock()
        self._counter += 1
        self._queue.append((self._counter, line))
        self._queue_chars += len(line) + 1
        dropped = 0
        while self._queue_chars > self.queue_limit and self._queue:
            _, old = self._queue.popleft()
            self._queue_chars -= len(old) + 1
            dropped += len(old) + 1
        if dropped:
            self.dropped_chars_total += dropped
            logger.info(
                "Очередь резюме переполнена: потеряны самые старые реплики, символов=%d", dropped
            )

    def poke(self) -> None:
        """Запускает обновление, если пора. Вызывается после каждой новой реплики."""
        if self._closed or self.running or not self._queue:
            return
        now = self._clock()
        if now < self._retry_after:
            return
        due = self._queue_chars >= self.trigger_chars or (
            self._reference is not None and now - self._reference >= self.interval_s
        )
        if not due:
            return
        batch = list(self._queue)
        self._task = asyncio.create_task(self._update(batch), name="session-summary")

    async def _update(self, batch: list[tuple[int, str]]) -> None:
        started = time.monotonic()
        last_id = batch[-1][0]
        evicted = "\n".join(line for _, line in batch)
        try:
            async with asyncio.timeout(self.call_timeout_s):
                result = await self.client.summarize(self.text, evicted, self.max_chars)
            summary = (result or "").strip()
            if not summary:
                raise ValueError("пустое резюме")
        except asyncio.CancelledError:
            raise
        except Exception as exc:
            # Не ошибка для пользователя: прошлое резюме остаётся, реплики ждут.
            self.failures_total += 1
            self._retry_after = self._clock() + self.retry_backoff_s
            logger.warning(
                "Резюме не обновлено, прошлое сохранено: класс=%s в_очереди_символов=%d",
                type(exc).__name__,
                self._queue_chars,
            )
            self._task = None
            return
        if self._closed:
            return
        self.text = summary[: self.max_chars].rstrip()
        self.updated_at = self._clock()
        self._reference = self.updated_at
        self.updates_total += 1
        while self._queue and self._queue[0][0] <= last_id:
            _, line = self._queue.popleft()
            self._queue_chars -= len(line) + 1
        logger.info(
            "Резюме обновлено: длина=%d вытеснено_реплик=%d задержка_мс=%d",
            len(self.text),
            len(batch),
            round((time.monotonic() - started) * 1000),
        )
        self._task = None
        # За время вызова очередь могла снова дорасти до порога.
        self.poke()

    async def close(self) -> None:
        """Закрытие сессии: задача отменяется, резюме и очередь удаляются."""
        self._closed = True
        task = self._task
        self._task = None
        if task is not None and task is not asyncio.current_task() and not task.done():
            task.cancel()
            await asyncio.gather(task, return_exceptions=True)
        self.text = ""
        self._queue.clear()
        self._queue_chars = 0
