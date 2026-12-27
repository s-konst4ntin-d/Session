"""Два слота ASR: финал remote > черновик remote > финал mic."""

from __future__ import annotations

import asyncio
import heapq
import itertools
import logging
from collections.abc import Awaitable, Callable
from dataclasses import dataclass, field

logger = logging.getLogger(__name__)

FINAL_REMOTE = 0
PARTIAL_REMOTE = 1
FINAL_MIC = 2


@dataclass(order=True, slots=True)
class AsrJob:
    priority: int
    order: int = field(init=False)
    utterance_id: str = field(compare=False)
    source: str = field(compare=False)
    kind: str = field(compare=False)
    pcm: bytes = field(compare=False, repr=False)
    t_start: int = field(compare=False)
    t_end: int = field(compare=False)
    submitted_at: float = field(compare=False)


JobHandler = Callable[[AsrJob], Awaitable[None]]


class AsrScheduler:
    """Ограниченная приоритетная очередь с отдельными worker на каждый слот."""

    def __init__(
        self,
        handler: JobHandler,
        *,
        slots: int = 2,
        queue_limit: int = 32,
    ) -> None:
        if not 1 <= slots <= 2:
            raise ValueError("GigaAM рассчитан не более чем на два слота")
        self.handler = handler
        self.slots = slots
        self.queue_limit = queue_limit
        self._heap: list[AsrJob] = []
        self._counter = itertools.count()
        self._condition = asyncio.Condition()
        self._workers: list[asyncio.Task] = []
        self._closed = False
        self._draining = False
        self.busy = 0
        self.dropped_partials = 0
        self.rejected_jobs = 0
        self.max_pending = 0

    @property
    def pending(self) -> int:
        return len(self._heap)

    @property
    def idle(self) -> bool:
        return not self._heap and self.busy == 0

    async def wait_idle(self) -> None:
        async with self._condition:
            await self._condition.wait_for(lambda: self.idle)

    def start(self) -> None:
        if self._workers:
            return
        self._workers = [
            asyncio.create_task(self._worker(index), name=f"asr-slot-{index}")
            for index in range(self.slots)
        ]

    def submit(self, job: AsrJob) -> bool:
        if self._closed or self._draining:
            return False
        if job.kind == "partial":
            # Черновик никогда не ждёт: свободный слот нужен уже сейчас.
            if self.busy + self.pending >= self.slots:
                self.dropped_partials += 1
                return False
        if self.pending >= self.queue_limit:
            self.rejected_jobs += 1
            return False
        job.order = next(self._counter)
        heapq.heappush(self._heap, job)
        self.max_pending = max(self.max_pending, self.pending)
        self._notify()
        return True

    def _notify(self) -> None:
        async def wake() -> None:
            async with self._condition:
                self._condition.notify_all()

        try:
            asyncio.get_running_loop().create_task(wake())
        except RuntimeError:
            pass

    async def _worker(self, slot: int) -> None:
        while True:
            async with self._condition:
                await self._condition.wait_for(
                    lambda: self._heap or self._closed
                )
                if self._closed:
                    return
                job = heapq.heappop(self._heap)
                self.busy += 1
            try:
                await self.handler(job)
            except asyncio.CancelledError:
                raise
            except Exception:
                logger.exception("Необработанная ошибка задания ASR в слоте %d", slot)
            finally:
                async with self._condition:
                    self.busy -= 1
                    self._condition.notify_all()

    async def drain(self, timeout: float | None = None) -> bool:
        """Ожидает принятые задания; timeout не отменяет их и не блокирует навсегда."""
        self._draining = True
        self._notify()
        try:
            async with asyncio.timeout(timeout):
                await self.wait_idle()
        except TimeoutError:
            return False
        return True

    @property
    def draining(self) -> bool:
        return self._draining

    def resume(self) -> None:
        self._draining = False
        self._notify()

    async def close(self, *, discard: bool = False) -> None:
        if self._closed:
            return
        if discard:
            self._heap.clear()
            self._notify()
        else:
            await self.drain()
        self._closed = True
        self._notify()
        if discard:
            for worker in self._workers:
                worker.cancel()
        await asyncio.gather(*self._workers, return_exceptions=True)
        self._workers.clear()
        self._heap.clear()
