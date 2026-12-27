"""asr_realtime.py — симуляция реального режима двух каналов (PLAN.md «Этап 0 → Нагрузка»).

Моделирует одновременную работу двух независимых каналов по правилам очереди
из PLAN.md «Этап 1 → Сервер помощника»:
- канал «Собеседник»: черновик раз в 1–1,5 с из накопленного куска текущей фразы
  (финал после паузы 700 мс); черновик пропускается, если оба слота заняты;
- канал «Вы»: только финалы, низкий приоритет;
- очередь на 2 слота (pool_size: 2) с приоритетами (asr_queue.py).

Каналы идут по общей шкале времени сценария и могут перебивать друг друга.
Метрики: p50/p95 задержки финала по каналам (от конца речи и от конца паузы
фиксации), доля пропущенных черновиков, рост очереди во времени, занятость слотов.

Запуск (из каталога server в контейнере py):
  docker compose -f compose.dev.yml run --rm py uv run --group bench python ../bench/asr_realtime.py --duration 1200 --debug
Ограничение задачи 01: один прогон 20 минут + не более двух коротких прогонов
по 2 минуты для отладки.
"""

from __future__ import annotations

import argparse
import asyncio
import json
import sys
import time
from dataclasses import dataclass, field
from pathlib import Path
from typing import Protocol

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
from asr_common import (  # noqa: E402
    AsrClient,
    AsrError,
    DEFAULT_BASE_URL,
    SAMPLE_RATE,
    make_wav_bytes,
    p95,
    stats,
)
from asr_queue import PriorityAsrQueue, make_job  # noqa: E402
from asr_scenario import DialogueScenario, Utterance  # noqa: E402
from make_fixtures import fixture_files, load_phrases  # noqa: E402

FINAL_PAUSE_SEC = 0.7  # пауза для фиксации финала, PLAN.md (начальный порог 700 мс)
DRAFT_INTERVAL_SEC = 1.25  # черновик не чаще раза в 1–1,5 с
SLOT_STALL_SEC = 3.0  # финал, ожидавший слот дольше этого, фиксируется в slow_finals


class Transcriber(Protocol):
    """Интерфейс распознавателя для симулятора — позволяет подставить фейк в тестах."""

    async def transcribe(self, wav: bytes, **kwargs) -> "AsrResponseLike": ...


@dataclass
class AsrResponseLike:
    status: int
    text: str
    elapsed: float = 0.0


@dataclass
class ChannelMetrics:
    """Накопитель метрик одного канала."""

    # Задержка финала от конца речи (включает паузу фиксации 0,7 с + распознавание)
    final_lat_speech_end: list[float] = field(default_factory=list)
    # Задержка финала от конца паузы фиксации (только ожидание слота + распознавание)
    final_lat_pause_end: list[float] = field(default_factory=list)
    draft_latencies: list[float] = field(default_factory=list)  # от конца куска до текста
    finals: int = 0
    drafts: int = 0
    empty_finals: int = 0  # финалы с пустым текстом (потенциально потерянный текст)
    errors: int = 0


@dataclass
class RunMetrics:
    """Сводка прогона."""

    remote: ChannelMetrics = field(default_factory=ChannelMetrics)
    self_: ChannelMetrics = field(default_factory=ChannelMetrics)
    dropped_drafts: int = 0
    submitted_drafts: int = 0
    skipped_drafts_inflight: int = 0  # тики, пропущенные из-за draft_inflight
    queue_max_pending: int = 0
    queue_wait_violations: int = 0  # моменты, когда pending > 4
    slot_busy_samples: int = 0
    slot_busy_sum: int = 0
    slow_finals: list[dict] = field(default_factory=list)
    queue_pending_timeline: list[dict] = field(default_factory=list)  # динамика очереди
    overlaps: int = 0  # реплики self, начавшиеся до конца речи remote


class PhraseAudioBank:
    """PCM фикстур и генерация кусков 'речь' заданной длительности."""

    def __init__(self, fixtures_dir: Path) -> None:
        import soundfile as sf

        files = fixture_files(fixtures_dir)
        if not files:
            raise SystemExit(f"Фикстуры не найдены в {fixtures_dir}; см. bench/make_fixtures.py")
        self._pcms: list[np.ndarray] = []
        for f in files:
            data, sr = sf.read(str(f), dtype="float32")
            if len(data.shape) > 1:
                data = data.mean(axis=1)
            if sr != SAMPLE_RATE:  # piper пишет 22050 Гц — приводим к 16 кГц
                new_len = int(len(data) * SAMPLE_RATE / sr)
                data = np.interp(
                    np.linspace(0.0, 1.0, new_len, endpoint=False),
                    np.linspace(0.0, 1.0, len(data), endpoint=False),
                    data,
                ).astype(np.float32)
            self._pcms.append(data)
        self._rng = np.random.default_rng(11)

    def speech_chunk(self, sec: float) -> np.ndarray:
        """Наращиваемый кусок речи длительности ~sec из циклических фикстур."""
        parts: list[np.ndarray] = []
        total = 0.0
        idx = int(self._rng.integers(0, len(self._pcms)))
        while total < sec:
            parts.append(self._pcms[idx % len(self._pcms)])
            total += len(self._pcms[idx % len(self._pcms)]) / SAMPLE_RATE
            idx += 1
            if total < sec:
                parts.append(np.zeros(int(0.25 * SAMPLE_RATE), dtype=np.float32))
        pcm = np.concatenate(parts)
        return pcm[: int(sec * SAMPLE_RATE)]


class RealtimeSimulator:
    """Связывает сценарий, банк аудио и очередь с распознавателем.

    Реплики разворачиваются по общей шкале времени (start_sec каждой реплики
    относится к старту прогона). Два «канала» — независимые корутины, поэтому
    возможны наложения: реплика «Вы» может начаться, пока собеседник ещё говорит.
    """

    def __init__(self, client: Transcriber, bank: PhraseAudioBank, debug: bool = False) -> None:
        self.client = client
        self.bank = bank
        self.debug = debug
        self.metrics = RunMetrics()
        self._clock_start = 0.0
        self._monitor_task: asyncio.Task | None = None

    def _now(self) -> float:
        return time.monotonic() - self._clock_start

    async def _execute(self, job, slot: int) -> None:
        """Исполнитель очереди: запрос к распознавателю."""
        chan = job.channel
        cm = self.metrics.remote if chan == "remote" else self.metrics.self_
        chunk = self.bank.speech_chunk(job.payload["sec"])  # type: ignore[index]
        wav = make_wav_bytes(chunk)
        try:
            resp = await self.client.transcribe(wav)
        except AsrError:
            cm.errors += 1
            return
        now = self._now()
        if job.kind == "final":
            cm.finals += 1
            cm.final_lat_speech_end.append(now - job.payload["speech_end_at"])
            cm.final_lat_pause_end.append(now - job.payload["pause_end_at"])
            if not resp.text.strip():
                cm.empty_finals += 1
            wait = now - job.submitted_at
            if wait > SLOT_STALL_SEC:
                self.metrics.slow_finals.append(
                    {"t": round(now, 1), "channel": chan, "wait_sec": round(wait, 2), "len_sec": job.payload["sec"]}
                )
            if self.debug:
                lat = now - job.payload["speech_end_at"]
                print(f"[{now:7.1f}s] финал {chan:6s} ({job.payload['sec']:4.1f} с): {lat:5.2f} с от конца речи", flush=True)
        else:
            cm.drafts += 1
            cm.draft_latencies.append(now - job.payload["chunk_end_at"])
            if self.debug:
                lat = now - job.payload["chunk_end_at"]
                print(f"[{now:7.1f}s] черновик {chan:6s} ({job.payload['sec']:4.1f} с): {lat:5.2f} с", flush=True)

    async def _monitor(self, queue: PriorityAsrQueue) -> None:
        """Раз в 100 мс: длина очереди (динамика), максимум и занятость слотов."""
        while True:
            await asyncio.sleep(0.1)
            now = self._now()
            self.metrics.queue_pending_timeline.append({"t": round(now, 1), "pending": queue.pending})
            self.metrics.queue_max_pending = max(self.metrics.queue_max_pending, queue.pending)
            if queue.pending > 4:
                self.metrics.queue_wait_violations += 1
            self.metrics.slot_busy_samples += 1
            self.metrics.slot_busy_sum += queue.slots_busy

    async def run(self, utterances: list[Utterance], extra_gap: float) -> RunMetrics:
        """Прогон по сценарию: каналы идут независимыми корутинами по общему таймлайну."""
        queue = PriorityAsrQueue(slots=2, executor=self._execute)
        self._clock_start = time.monotonic()
        self._monitor_task = asyncio.ensure_future(self._monitor(queue))
        # Подсчёт наложений: реплика self, начавшаяся до конца речи remote
        remote_intervals = [(u.start_sec, u.end_sec) for u in utterances if u.channel == "remote"]
        for u in utterances:
            if u.channel == "self":
                for rs, re in remote_intervals:
                    if rs < u.start_sec < re:
                        self.metrics.overlaps += 1
                        break
        tasks: list[asyncio.Task] = []
        try:
            for ut in utterances:
                coro = self._run_remote(ut, queue) if ut.channel == "remote" else self._run_self(ut, queue)
                task = asyncio.ensure_future(coro)
                tasks.append(task)
                # Ждём старта этой реплики по сценарию, прежде чем планировать следующую
                await asyncio.sleep(max(0.0, ut.start_sec - self._now()))
            await asyncio.gather(*tasks, return_exceptions=True)
            await queue.close()
        finally:
            self._monitor_task.cancel()
            await asyncio.gather(self._monitor_task, return_exceptions=True)
        self.metrics.dropped_drafts = queue.dropped_drafts
        return self.metrics

    async def _run_remote(self, ut: Utterance, queue: PriorityAsrQueue) -> None:
        """Канал 'Собеседник': черновик = накопленный кусок текущей фразы, шаг 1,25 с.

        Финал отправляется после паузы 0,7 с от конца речи. Каждый следующий
        черновик заменяет предыдущий (не накапливаем запросы к одной фразе).
        Флаг draft_inflight сбрасывается по завершении задания через on_done;
        если черновик отброшен очередью (слоты заняты), флаг не выставляется.
        """
        await asyncio.sleep(max(0.0, ut.start_sec - self._now()))
        speech_end = self._now() + ut.speech_sec
        t0 = self._now()
        # Первый черновик быстрее: даже короткая фраза успевает дать черновик
        first_interval = min(DRAFT_INTERVAL_SEC, max(0.3, ut.speech_sec * 0.3))
        next_draft = t0 + first_interval
        draft_inflight = False

        def on_draft_done():
            nonlocal draft_inflight
            draft_inflight = False

        while self._now() < speech_end:
            await asyncio.sleep(max(0.0, next_draft - self._now()))
            if self._now() >= speech_end:
                break
            if draft_inflight:
                # Предыдущий черновик ещё исполняется — пропускаем тик.
                # Флаг сбрасывается только в on_done (по завершении задания).
                self.metrics.skipped_drafts_inflight += 1
                next_draft += DRAFT_INTERVAL_SEC
                continue
            # Сначала пробуем поставить черновик: если слоты заняты, очередь
            # его отбросит (dropped_drafts), а draft_inflight не выставится —
            # следующий тик попробует снова.
            acc = self._now() - t0
            self.metrics.submitted_drafts += 1
            accepted = queue.submit(
                make_job(
                    "draft",
                    "remote",
                    payload={"sec": acc, "chunk_end_at": self._now(), "on_done": on_draft_done},
                )
            )
            if accepted:
                draft_inflight = True
            next_draft += DRAFT_INTERVAL_SEC
        # Финал: ждём паузу 700 мс после конца речи
        await asyncio.sleep(max(0.0, speech_end + FINAL_PAUSE_SEC - self._now()))
        pause_end = self._now()
        queue.submit(
            make_job("final", "remote", payload={"sec": ut.speech_sec, "speech_end_at": speech_end, "pause_end_at": pause_end})
        )

    async def _run_self(self, ut: Utterance, queue: PriorityAsrQueue) -> None:
        """Канал 'Вы': только финал после паузы 0,7 с от конца речи."""
        await asyncio.sleep(max(0.0, ut.start_sec - self._now()))
        speech_end = self._now() + ut.speech_sec
        await asyncio.sleep(ut.speech_sec + FINAL_PAUSE_SEC)
        pause_end = self._now()
        queue.submit(
            make_job("final", "self", payload={"sec": ut.speech_sec, "speech_end_at": speech_end, "pause_end_at": pause_end})
        )


def channel_summary(cm: ChannelMetrics) -> dict:
    return {
        "finals": cm.finals,
        "final_latency_speech_end": stats(cm.final_lat_speech_end),
        "final_latency_pause_end": stats(cm.final_lat_pause_end),
        "drafts": cm.drafts,
        "draft_latency": stats(cm.draft_latencies) if cm.draft_latencies else None,
        "empty_finals": cm.empty_finals,
        "errors": cm.errors,
    }


async def main_async(args: argparse.Namespace) -> dict:
    phrases = load_phrases()
    scenario = DialogueScenario(args.duration, phrases, seed=args.seed)
    utterances = scenario.generate()
    speech_total = sum(u.speech_sec for u in utterances)
    channel_scenarios = {
        channel: {
            "utterances": sum(1 for u in utterances if u.channel == channel),
            "speech_minutes": round(
                sum(u.speech_sec for u in utterances if u.channel == channel) / 60, 3
            ),
        }
        for channel in ("remote", "self")
    }
    print(
        f"Сценарий: {len(utterances)} реплик "
        f"(remote {channel_scenarios['remote']['utterances']}, "
        f"self {channel_scenarios['self']['utterances']}), "
        f"речь {speech_total / 60:.1f} мин, разговор ~{args.duration / 60:.1f} мин"
    )

    client = AsrClient(base_url=args.base_url, timeout=args.timeout)
    bank = PhraseAudioBank(Path(args.fixtures))
    # Прогрев модели (PLAN.md: при запуске один короткий запрос прогревает модель).
    await client.transcribe(make_wav_bytes(bank.speech_chunk(1.0)))

    sim = RealtimeSimulator(client, bank, debug=args.debug)
    started = time.perf_counter()
    metrics = await sim.run(utterances, extra_gap=args.extra_gap)
    wall = time.perf_counter() - started

    p95_remote_pause_end = p95(metrics.remote.final_lat_pause_end)
    result = {
        "base_url": args.base_url,
        "duration_sec": args.duration,
        "wall_sec": round(wall, 1),
        "speech_minutes": round(speech_total / 60, 1),
        "utterances": len(utterances),
        "channel_scenarios": channel_scenarios,
        "overlaps": metrics.overlaps,
        "final_pause_sec": FINAL_PAUSE_SEC,
        "draft_interval_sec": DRAFT_INTERVAL_SEC,
        "remote": channel_summary(metrics.remote),
        "self": channel_summary(metrics.self_),
        "queue": {
            "dropped_drafts": metrics.dropped_drafts,
            "submitted_drafts": metrics.submitted_drafts,
            "skipped_drafts_inflight": metrics.skipped_drafts_inflight,
            "drop_ratio": round(metrics.dropped_drafts / max(1, metrics.submitted_drafts + metrics.skipped_drafts_inflight), 3),
            "max_pending": metrics.queue_max_pending,
            "wait_violations": metrics.queue_wait_violations,
            "slot_busy_mean": round(metrics.slot_busy_sum / max(1, metrics.slot_busy_samples), 3),
        },
        "slow_finals": metrics.slow_finals[:20],
        "queue_pending_timeline": metrics.queue_pending_timeline,
        "p95_final_remote_pause_end": p95_remote_pause_end,
        "target_p95_sec": 1.5,
        "target_met": bool(metrics.remote.final_lat_pause_end) and p95_remote_pause_end <= 1.5,
    }
    return result


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--base-url", default=DEFAULT_BASE_URL, help="адрес сервера распознавания")
    parser.add_argument("--fixtures", default=str(Path(__file__).resolve().parent / "fixtures"), help="каталог фикстур WAV")
    parser.add_argument("--duration", type=float, default=1200.0, help="длительность разговора, с (прод: 1200)")
    parser.add_argument("--seed", type=int, default=42, help="сид диалога (детерминированность)")
    parser.add_argument("--extra-gap", type=float, default=0.0, help="задержка старта реплик, с (замедление для отладки)")
    parser.add_argument("--timeout", type=float, default=180.0, help="тайм-аут запроса, с")
    parser.add_argument("--debug", action="store_true", help="печать каждого результата")
    parser.add_argument("--out", default="", help="записать JSON в файл")
    args = parser.parse_args()

    result = asyncio.run(main_async(args))
    print(json.dumps(result, ensure_ascii=False, indent=2))
    if args.out:
        Path(args.out).parent.mkdir(parents=True, exist_ok=True)
        Path(args.out).write_text(json.dumps(result, ensure_ascii=False, indent=2))
        print(f"JSON записан: {args.out}")
    verdict = "ПРОХОДИТ" if result["target_met"] else "НЕ ПРОХОДИТ"
    print(
        f"Цель p95 финала собеседника <= 1,5 с (от фиксации конца фразы VAD): {verdict} "
        f"(p95 = {result['p95_final_remote_pause_end']:.2f} с)"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
