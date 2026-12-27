"""Тесты симулятора realtime и сценария на фейковом распознавателе.

Проверяемые пункты (ревью задачи 01, блокеры 1, 2, 4):
- каналы «Собеседник» и «Вы» идут независимыми корутинами; реплики «Вы» в
  паузах remote, только overlap_ratio перебивает; внутри канала нет наложений;
- draft_inflight сбрасывается по завершении задания; отброшенный черновик
  флаг не выставляет; фраза 8 с при мгновенном ASR даёт ≥ 5 черновиков;
- при медленном ASR тики честно уходят в skipped_drafts_inflight;
- реальный тест: dropped_drafts > 0 при обоих занятых слотах;
- задержка финала считается отдельно от конца речи и от конца паузы 0,7 с.
"""

import argparse
import asyncio
import sys
import time
from pathlib import Path

import pytest

sys.path.insert(0, str(Path(__file__).resolve().parent.parent.parent / "bench"))

from asr_realtime import (  # noqa: E402
    FINAL_PAUSE_SEC,
    RealtimeSimulator,
    Utterance,
)
from asr_scenario import DialogueScenario  # noqa: E402
from make_fixtures import load_phrases  # noqa: E402


class FakeAsr:
    """Фейковый распознаватель: отвечает после заданной задержки."""

    def __init__(self, latency: float = 0.0):
        self.latency = latency
        self.calls: list[dict] = []

    async def transcribe(self, wav: bytes, **kwargs):
        self.calls.append({"wav_len": len(wav)})
        if self.latency > 0:
            await asyncio.sleep(self.latency)
        return type("Resp", (), {"status": 200, "text": "текст", "elapsed": self.latency})()


class FakeBank:
    """Фейковый банк аудио: не нужны настоящие фикстуры."""

    def speech_chunk(self, sec: float):
        import numpy as np

        return np.zeros(int(sec * 16000), dtype=np.float32)


def _count_overlaps(utterances: list[Utterance], channel_a: str, channel_b: str) -> int:
    """Число реплик channel_a, начавшихся во время речи channel_b."""
    b_intervals = [(u.start_sec, u.end_sec) for u in utterances if u.channel == channel_b]
    return sum(
        1
        for u in utterances
        if u.channel == channel_a and any(bs < u.start_sec < be for bs, be in b_intervals)
    )


def _count_self_overlaps(utterances: list[Utterance], channel: str) -> int:
    """Число пар реплик одного канала, пересекающихся по времени."""
    utts = sorted([u for u in utterances if u.channel == channel], key=lambda u: u.start_sec)
    count = 0
    for i, u in enumerate(utts):
        for v in utts[i + 1:]:
            if v.start_sec < u.end_sec:
                count += 1
    return count


class TestScenarioOverlaps:
    def test_self_in_remote_pauses_overlap_ratio(self):
        """Доля реплик «Вы» внутри речи remote ≈ overlap_ratio; самоналожений нет."""
        duration = 120.0
        overlap_ratio = 0.3
        scenario = DialogueScenario(duration, ["фраза"], seed=17, overlap_ratio=overlap_ratio)
        utterances = scenario.generate()
        self_ut = [u for u in utterances if u.channel == "self"]
        assert len(self_ut) > 0
        overlaps = _count_overlaps(utterances, "self", "remote")
        # Фактическая доля близка к overlap_ratio (±0.15)
        actual_ratio = overlaps / len(self_ut)
        assert abs(actual_ratio - overlap_ratio) < 0.15, (
            f"фактическая доля наложений {actual_ratio:.2f} не близка к {overlap_ratio}"
        )
        # Внутри канала «Вы» наложений нет
        assert _count_self_overlaps(utterances, "self") == 0
        # Внутри канала «Собеседник» наложений нет
        assert _count_self_overlaps(utterances, "remote") == 0

    def test_default_overlap_ratio_is_20_percent(self):
        """По умолчанию ~20% реплик «Вы» перебивают собеседника."""
        duration = 120.0
        scenario = DialogueScenario(duration, ["фраза"], seed=42)
        utterances = scenario.generate()
        self_ut = [u for u in utterances if u.channel == "self"]
        overlaps = _count_overlaps(utterances, "self", "remote")
        actual_ratio = overlaps / max(1, len(self_ut))
        assert 0.05 < actual_ratio < 0.40, f"фактическая доля {actual_ratio:.2f} вне ожидаемого диапазона"

    def test_no_utterance_starts_after_duration(self):
        """Ревью: лишние self отбрасываются, а не сдвигаются за границу 1200 с."""
        utterances = DialogueScenario(1200, seed=42).generate()
        assert all(u.start_sec < 1200 for u in utterances)
        assert max(u.end_sec for u in utterances) <= 1212
        assert _count_self_overlaps(utterances, "self") == 0
        assert _count_self_overlaps(utterances, "remote") == 0

    def test_realtime_fixture_scenario_stays_within_duration(self):
        """Конфигурация asr_realtime с load_phrases соблюдает те же ограничения."""
        utterances = DialogueScenario(1200, load_phrases(), seed=42).generate()
        assert all(u.start_sec < 1200 for u in utterances)
        assert max(u.end_sec for u in utterances) <= 1212
        assert _count_self_overlaps(utterances, "self") == 0
        assert _count_self_overlaps(utterances, "remote") == 0
        self_ut = [u for u in utterances if u.channel == "self"]
        actual_ratio = _count_overlaps(utterances, "self", "remote") / len(self_ut)
        assert 0.15 <= actual_ratio <= 0.25


class TestDraftLifecycle:
    async def test_eight_sec_phrase_gives_five_drafts(self):
        """Фраза 8 с при мгновенном ASR даёт не меньше 5 выполненных черновиков."""
        ut = Utterance("remote", 0.0, 8.0, "фраза")
        sim = RealtimeSimulator(FakeAsr(latency=0.0), FakeBank(), debug=False)
        metrics = await sim.run([ut], extra_gap=0.0)
        # Первый черновик через ~0,3 с, далее каждые 1,25 с: 0,3; 1,55; 2,8; 4,05; 5,3 → 5
        assert metrics.remote.drafts >= 5, f"черновиков {metrics.remote.drafts}, ожидалось ≥ 5"
        assert metrics.skipped_drafts_inflight == 0

    async def test_slow_asr_skips_draft_ticks(self):
        """При медленном ASR тики черновика уходят в skipped_drafts_inflight."""
        ut = Utterance("remote", 0.0, 8.0, "фраза")
        # ASR занят 2,0 с: черновик с 0,3 с ещё исполняется (до 2,3 с), когда
        # приходит тик 1,55 с (интервал 1,25 с) → skipped. Черновик с 2,3 с
        # (выполнится с 2,3 по 4,3) ещё исполняется при тике 2,8 с → skipped.
        # Черновик с 3,55 с (4,3–6,3) ещё исполняется при тике 4,05 с → skipped.
        # Итого ≥ 3 skipped.
        sim = RealtimeSimulator(FakeAsr(latency=2.0), FakeBank(), debug=False)
        metrics = await sim.run([ut], extra_gap=0.0)
        # Должны быть и выполненные черновики, и пропущенные тики
        assert metrics.remote.drafts > 0
        assert metrics.skipped_drafts_inflight >= 3, (
            f"skipped {metrics.skipped_drafts_inflight}, ожидалось ≥ 3"
        )

    async def test_dropped_draft_does_not_set_inflight(self, monkeypatch):
        """После отброшенного draft следующий тик действительно принимается."""
        from asr_queue import PriorityAsrQueue

        class ControlledQueue:
            def __init__(self, slots, executor):
                self.real = PriorityAsrQueue(slots=slots, executor=executor)
                self.answers = iter([True, False, True])
                self.attempts = 0

            @property
            def dropped_drafts(self):
                return self.real.dropped_drafts + 1

            def submit(self, job):
                self.attempts += 1
                if next(self.answers):
                    return self.real.submit(job)
                return False

            @property
            def pending(self):
                return self.real.pending

            @property
            def slots_busy(self):
                return self.real.slots_busy

            async def close(self):
                await self.real.close()

        import asr_realtime

        monkeypatch.setattr(asr_realtime, "PriorityAsrQueue", ControlledQueue)
        monkeypatch.setattr(asr_realtime, "DRAFT_INTERVAL_SEC", 0.01)
        sim = RealtimeSimulator(FakeAsr(latency=0.0), FakeBank(), debug=False)
        metrics = await sim.run([Utterance("remote", 0.0, 0.1, "фраза")], extra_gap=0.0)
        assert metrics.submitted_drafts >= 3
        assert metrics.remote.drafts >= 2
        assert metrics.skipped_drafts_inflight == 0


class TestDraftDropping:
    async def test_dropped_drafts_greater_than_zero(self):
        """Реальный тест: три длинные фразы стартуют одновременно, черновики отбрасываются."""
        # Три фразы по 12 с с разными стартами: первые два финала займут слоты,
        # черновики третьей и последующих будут отброшены (PLAN.md).
        utts = [
            Utterance("remote", 0.0, 12.0, "фраза"),
            Utterance("remote", 0.1, 12.0, "фраза"),
            Utterance("remote", 0.2, 12.0, "фраза"),
        ]
        sim = RealtimeSimulator(FakeAsr(latency=0.5), FakeBank(), debug=False)
        metrics = await sim.run(utts, extra_gap=0.0)
        assert metrics.dropped_drafts > 0, "должны быть отброшенные черновики"


class TestWallAndLatency:
    async def test_wall_duration_matches(self):
        """Длительность прогона по часам совпадает с заказанной (без запаса)."""
        duration = 20.0
        scenario = DialogueScenario(duration, ["фраза"], seed=3)
        utterances = scenario.generate()
        sim = RealtimeSimulator(FakeAsr(latency=0.0), FakeBank(), debug=False)
        started = time.perf_counter()
        metrics = await sim.run(utterances, extra_gap=0.0)
        wall = time.perf_counter() - started
        last_end = max(u.end_sec for u in utterances)
        assert wall >= last_end, f"wall {wall:.1f} < last_end {last_end}"
        assert wall < duration * 1.5, f"wall {wall:.1f} сильно больше duration {duration}"
        assert metrics.remote.finals > 0 or metrics.self_.finals > 0

    async def test_final_latency_measured_from_speech_end_and_pause_end(self):
        """Задержка финала отсчитывается от конца речи и от конца паузы 0,7 с."""
        duration = 15.0
        scenario = DialogueScenario(duration, ["фраза"], seed=5)
        utterances = scenario.generate()
        sim = RealtimeSimulator(FakeAsr(latency=0.0), FakeBank(), debug=False)
        metrics = await sim.run(utterances, extra_gap=0.0)
        for lat_se, lat_pe in zip(
            metrics.remote.final_lat_speech_end, metrics.remote.final_lat_pause_end
        ):
            assert lat_se > lat_pe, "от конца речи задержка должна быть больше"
            diff = lat_se - lat_pe
            assert 0.5 < diff < 1.0, f"разница {diff:.2f} ≈ пауза фиксации 0,7 с"


class TestMainWithFakeAsr:
    async def test_target_uses_pause_end_not_speech_end(self, tmp_path, monkeypatch):
        """main_async с фейком: цель от фиксации VAD, без реальных сетевых вызовов."""
        import asr_realtime

        class OnePhraseScenario:
            def __init__(self, duration, phrases, seed):
                pass

            def generate(self):
                return [Utterance("remote", 0.0, 17.0, "фраза")]

        fake = FakeAsr(latency=1.55)
        monkeypatch.setattr(asr_realtime, "AsrClient", lambda **kwargs: fake)
        monkeypatch.setattr(asr_realtime, "PhraseAudioBank", lambda path: FakeBank())
        monkeypatch.setattr(asr_realtime, "DialogueScenario", OnePhraseScenario)
        args = argparse.Namespace(
            duration=1200.0,
            seed=42,
            fixtures=str(tmp_path),
            base_url="http://fake",
            timeout=1.0,
            debug=False,
            extra_gap=0.0,
        )
        result = await asr_realtime.main_async(args)
        assert result["p95_final_remote_pause_end"] == pytest.approx(1.55, abs=0.05)
        assert result["target_met"] is False
        assert result["remote"]["final_latency_speech_end"]["p95"] > 2.2
        assert result["channel_scenarios"]["remote"]["utterances"] == 1
