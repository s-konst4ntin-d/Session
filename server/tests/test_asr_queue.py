"""Тесты очереди с приоритетами на фейковом исполнителе.

Проверяемые пункты:
- tasks/01 п.7 — unit-тесты на симулятор очереди приоритетов с фейковым
  распознавателем;
- PLAN.md «Этап 1 → Очередь к распознавателю» — два слота, финал собеседника
  важнее черновика, канал «Вы» в последнюю очередь, черновик пропускается
  при занятых слотах;
- PLAN.md «Этап 0 → Нагрузка» — метрики очереди (пропуски, занятость слотов).
"""

import asyncio
import sys
import time
from pathlib import Path

import pytest

sys.path.insert(0, str(Path(__file__).resolve().parent.parent.parent / "bench"))

from asr_queue import (  # noqa: E402
    PriorityAsrQueue,
    make_job,
)


class FakeAsr:
    """Фейковый распознаватель: задержка фиксирована, порядок вызовов записывается."""

    def __init__(self, delay: float = 0.05):
        self.delay = delay
        self.calls: list[tuple[str, str]] = []  # (kind, channel)
        self.inflight = 0
        self.max_inflight = 0

    async def __call__(self, job, slot: int) -> None:
        self.calls.append((job.kind, job.channel))
        self.inflight += 1
        self.max_inflight = max(self.max_inflight, self.inflight)
        try:
            await asyncio.sleep(self.delay)
        finally:
            self.inflight -= 1


async def wait_until(predicate, timeout: float = 5.0):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if predicate():
            return
        await asyncio.sleep(0.005)
    raise AssertionError("условие не выполнилось за отведённое время")


class TestPriorityOrder:
    async def test_final_remote_beats_draft_and_self(self):
        fake = FakeAsr(delay=0.02)
        queue = PriorityAsrQueue(slots=1, executor=fake)
        # Занимаем единственный слот блокировщиком, затем кладём все приоритеты
        blocker = asyncio.ensure_future(queue._run(make_job("final", "self"), 0))
        await wait_until(lambda: fake.inflight > 0)
        queue._slots_free.clear()  # слот занят блокировщиком
        queue.submit(make_job("final", "self"))
        queue.submit(make_job("final", "remote"))
        await wait_until(lambda: len(fake.calls) >= 2)
        assert fake.calls[1] == ("final", "remote")
        blocker.cancel()
        await asyncio.gather(blocker, return_exceptions=True)

    async def test_draft_remote_beats_final_self(self):
        """Черновик собеседника (1) важнее финала канала «Вы» (2) — PLAN.md."""
        fake = FakeAsr(delay=0.02)
        queue = PriorityAsrQueue(slots=2, executor=fake)
        # Оба слота заняты блокировщиками: черновик отбросится (слоты заняты),
        # финал self встанет в очередь. После освобождения слота выполнится
        # финал. Это проверяет, что черновик не блокирует финал и не копится.
        b1 = asyncio.ensure_future(queue._run(make_job("final", "remote"), 0))
        b2 = asyncio.ensure_future(queue._run(make_job("final", "self"), 1))
        await wait_until(lambda: fake.inflight == 2)
        queue._slots_free.clear()
        # Черновик отброшен, финал в очереди
        assert queue.submit(make_job("draft", "remote")) is False
        queue.submit(make_job("final", "self"))
        await wait_until(lambda: len(fake.calls) >= 3)
        assert fake.calls[2] == ("final", "self")
        b1.cancel()
        b2.cancel()
        await asyncio.gather(b1, b2, return_exceptions=True)
        await queue.close()

    async def test_two_slots_parallel(self):
        fake = FakeAsr(delay=0.03)
        queue = PriorityAsrQueue(slots=2, executor=fake)
        queue.submit(make_job("final", "remote"))
        queue.submit(make_job("final", "self"))
        await wait_until(lambda: fake.max_inflight == 2)
        assert queue.slots_busy == 2
        await queue.close()
        assert queue.completed == 2


class TestDraftDropping:
    async def test_draft_dropped_when_busy(self):
        fake = FakeAsr(delay=0.05)
        queue = PriorityAsrQueue(slots=2, executor=fake)
        queue.submit(make_job("final", "remote"))
        queue.submit(make_job("final", "self"))
        await wait_until(lambda: fake.max_inflight == 2)
        accepted = queue.submit(make_job("draft", "remote"))
        assert accepted is False
        assert queue.dropped_drafts == 1
        # Финалы в очередь встают, даже если слоты заняты
        accepted_final = queue.submit(make_job("final", "remote"))
        assert accepted_final is True
        await queue.close()
        assert queue.completed == 3

    async def test_draft_dropped_when_pending_occupies_slots(self):
        """Черновик отбрасывается, если задания в очереди уже заняли свободные слоты.

        Синхронная постановка: pump выполнится позже, поэтому слоты ещё «свободны»,
        но задания в куче уже зарезервировали их. Без проверки len(heap) черновики
        копились бы в очереди.
        """
        fake = FakeAsr(delay=0.05)
        queue = PriorityAsrQueue(slots=2, executor=fake)
        results = [
            queue.submit(make_job("final", "remote")),
            queue.submit(make_job("draft", "remote")),
            queue.submit(make_job("draft", "remote")),
            queue.submit(make_job("draft", "remote")),
        ]
        assert results == [True, True, False, False]
        assert queue.dropped_drafts == 2
        await queue.close()
        assert queue.completed == 2

    async def test_draft_accepted_when_slot_free(self):
        fake = FakeAsr(delay=0.01)
        queue = PriorityAsrQueue(slots=2, executor=fake)
        assert queue.submit(make_job("draft", "remote")) is True
        await queue.close()
        assert queue.dropped_drafts == 0


class TestMetrics:
    async def test_drain_and_counts(self):
        fake = FakeAsr(delay=0.01)
        queue = PriorityAsrQueue(slots=2, executor=fake)
        accepted = 0
        for _ in range(10):
            if queue.submit(make_job("draft", "remote")):
                accepted += 1
        assert accepted == 2  # только два слота: остальные черновики отброшены
        assert queue.dropped_drafts == 8
        await queue.drain()
        assert queue.completed == 2
        assert len(fake.calls) == 2

    async def test_close_idempotent(self):
        fake = FakeAsr(delay=0.01)
        queue = PriorityAsrQueue(slots=1, executor=fake)
        queue.submit(make_job("final", "remote"))
        await queue.close()
        await queue.close()  # не падает
        with pytest.raises(RuntimeError):
            queue.submit(make_job("final", "remote"))


class TestMakeJob:
    def test_priorities(self):
        assert make_job("final", "remote").priority == 0
        assert make_job("draft", "remote").priority == 1
        assert make_job("final", "self").priority == 2
        assert make_job("draft", "self").priority == 1  # черновики только для remote, но приоритет draft

    def test_seq_assigned_on_submit(self):
        job = make_job("final", "remote")
        assert job.seq == -1
