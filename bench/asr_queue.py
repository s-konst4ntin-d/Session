"""Симулятор очереди к распознавателю с двумя слотами и приоритетами.

Подпункт плана: PLAN.md «Этап 1 → Сервер помощника → Очередь к распознавателю»
и «Этап 0 → Нагрузка». Используется в asr_realtime.py (реальный сервер) и в
тестах (фейковый исполнитель). Чистая логика: никаких сетевых вызовов.
"""

from __future__ import annotations

import asyncio
import heapq
import itertools
import time
from collections.abc import Awaitable, Callable
from dataclasses import dataclass, field

# Приоритеты каналов (меньше = важнее). PLAN.md «Очередь к распознавателю»:
# финал собеседника > черновик собеседника > финал канала «Вы».
PRIORITY_FINAL_REMOTE = 0
PRIORITY_DRAFT_REMOTE = 1
PRIORITY_FINAL_SELF = 2

FINAL_PRIORITIES = {PRIORITY_FINAL_REMOTE, PRIORITY_FINAL_SELF}


@dataclass(order=True)
class Job:
    """Задание в очереди. Сравнение — только по (приоритет, порядковый номер)."""

    priority: int
    seq: int
    kind: str = field(compare=False)  # "final" | "draft"
    channel: str = field(compare=False)  # "remote" | "self"
    submitted_at: float = field(compare=False)  # монотонные часы, с
    payload: object = field(compare=False, default=None)


class PriorityAsrQueue:
    """Очередь с приоритетами на N слотов.

    - Слоты освобождаются по завершении исполнителя; исполнитель получает (job, slot).
    - Черновик (kind="draft"), пришедший, когда свободных слотов нет, отбрасывается
      (PLAN.md: «Если слот занят, черновик пропускается») и учитывается в dropped_drafts.
    - Финалы всегда ставятся в очередь и ждут слота.
    """

    def __init__(
        self,
        slots: int,
        executor: Callable[[Job, int], Awaitable[None]],
    ) -> None:
        self._slots_total = slots
        self._executor = executor
        self._heap: list[Job] = []
        self._seq = itertools.count()
        self._slots_free: set[int] = set(range(slots))
        self._workers: set[asyncio.Task] = set()
        self._closed = False
        # Метрики
        self.dropped_drafts = 0
        self.enqueued = 0
        self.completed = 0

    @property
    def slots_total(self) -> int:
        return self._slots_total

    @property
    def slots_busy(self) -> int:
        return self._slots_total - len(self._slots_free)

    @property
    def pending(self) -> int:
        return len(self._heap)

    def submit(self, job: Job) -> bool:
        """Постановка задания. Возвращает False, если черновик отброшен (слоты заняты).

        Метод синхронный: pump выполняется через call_soon, чтобы корректно
        работал из синхронных фикстур и callback'ов (например, task.done_callback).

        Черновик принимается, только если есть свободный слот с учётом заданий,
        уже ждущих в очереди (иначе при синхронной постановке пачкой черновики
        копятся в очереди, что нарушает правило PLAN.md «если слот занят,
        черновик пропускается»).
        """
        if self._closed:
            raise RuntimeError("очередь закрыта")
        if job.kind == "draft" and len(self._slots_free) <= len(self._heap):
            self.dropped_drafts += 1
            return False
        job.seq = next(self._seq)
        heapq.heappush(self._heap, job)
        self.enqueued += 1
        try:
            loop = asyncio.get_running_loop()
        except RuntimeError:
            self._pump()
        else:
            # call_soon, чтобы корректно работал из синхронных фикстур
            # и callback'ов. Для тестов приоритета синхронной постановки
            # предоставляем явный pump.
            loop.call_soon(self._pump)
        return True

    def pump_now(self) -> None:
        """Немедленный pump (для тестов синхронной постановки)."""
        self._pump()

    def _pump(self) -> None:
        while self._slots_free and self._heap:
            slot = self._slots_free.pop()
            job = heapq.heappop(self._heap)
            task = asyncio.ensure_future(self._run(job, slot))
            self._workers.add(task)
            task.add_done_callback(self._workers.discard)

    async def _run(self, job: Job, slot: int) -> None:
        try:
            await self._executor(job, slot)
        finally:
            self.completed += 1
            # Колбэк на завершение (например, сброс draft_inflight в симуляторе)
            if isinstance(job.payload, dict) and callable(job.payload.get("on_done")):
                job.payload["on_done"]()
            self._slots_free.add(slot)
            if not self._closed:
                self._pump()

    async def drain(self) -> None:
        """Дождаться выполнения всех принятых заданий (включая неподхваченные)."""
        while True:
            self._pump()  # подхватить хвост очереди, пока есть слоты
            if not self._heap and not self._workers:
                break
            await asyncio.sleep(0.005)

    async def close(self) -> None:
        """Дождаться конца и завершить воркеров (идемпотентно)."""
        if self._closed:
            return
        await self.drain()
        self._closed = True
        for task in list(self._workers):
            task.cancel()
        await asyncio.gather(*self._workers, return_exceptions=True)


def make_job(kind: str, channel: str, submitted_at: float | None = None, payload: object = None) -> Job:
    """Фабрика заданий с приоритетом по правилам PLAN.md."""
    if kind == "draft":
        priority = PRIORITY_DRAFT_REMOTE
    elif channel == "self":
        priority = PRIORITY_FINAL_SELF
    else:
        priority = PRIORITY_FINAL_REMOTE
    return Job(
        priority=priority,
        seq=-1,  # назначается при submit
        kind=kind,
        channel=channel,
        submitted_at=submitted_at if submitted_at is not None else time.monotonic(),
        payload=payload,
    )
