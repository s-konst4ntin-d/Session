"""End-to-end тест WER на фейковом распознавателе.

Проверяемые пункты (ревью задачи 01, blocker 3):
- числа и латиница извлекаются из исходных строк эталона и гипотезы;
- для чисел и латиницы возвращается WER без вводящего в заблуждение recall;
- полный путь расчёта вызывает настоящий main_async с monkeypatch AsrClient
  и проверяет, что «15:30», «3,5» и «TCP/IP» при идеальном ответе дают WER 0.
"""

import asyncio
import io
import sys
import wave
from pathlib import Path

import numpy as np
import pytest

sys.path.insert(0, str(Path(__file__).resolve().parent.parent.parent / "bench"))

from asr_text import latin_tokens, number_tokens  # noqa: E402
from asr_wer import _subset_metrics, channel_for_wav, load_manifest  # noqa: E402


class FakeResp:
    def __init__(self, text: str):
        self.status = 200
        self.text = text
        self.elapsed = 0.0


class TestChannelGrouping:
    def test_prefixes(self):
        assert channel_for_wav(Path("r_001.wav")) == "remote"
        assert channel_for_wav(Path("m_001.wav")) == "mic"
        assert channel_for_wav(Path("sample.wav")) == "other"


class TestNumberTokens:
    def test_time_not_slashed(self):
        """15:30 не должно превращаться в 1530."""
        assert number_tokens("встреча в 15:30") == ["15", "30"]

    def test_decimal_not_slashed(self):
        """3,5 не должно превращаться в 35."""
        assert number_tokens("сумма 3,5 рубля") == ["3.5"]

    def test_mixed(self):
        assert number_tokens("в 15:30 и 3,14") == ["15", "30", "3.14"]


class TestLatinTokens:
    def test_tcp_ip_preserved(self):
        assert latin_tokens("через TCP/IP") == ["tcp/ip"]

    def test_v2_preserved(self):
        assert latin_tokens("версия v2.0") == ["v2.0"]

    def test_c_plus_plus_partial(self):
        # '++' удаляется как пунктуация, но 'c' остаётся
        assert latin_tokens("язык C++") == ["c"]


class TestSubsetMetrics:
    def test_numbers_from_raw_strings(self):
        """Числа извлекаются из исходных строк, не из нормализованных."""
        refs = ["встреча в 15:30", "сумма 3,5 рубля"]
        hyps = ["встреча в 15 30", "сумма 3.5 рубля"]
        result = _subset_metrics(refs, hyps, number_tokens)
        assert result is not None
        assert result["tokens"] == 3  # 15, 30, 3.5
        assert result["wer"] == pytest.approx(0.0, abs=1e-6)
        assert "recall" not in result

    def test_numbers_mismatch(self):
        refs = ["в 15:30"]
        hyps = ["в 14:25"]
        result = _subset_metrics(refs, hyps, number_tokens)
        assert result["wer"] == pytest.approx(1.0)

    def test_latin_from_raw_strings(self):
        refs = ["используем PostgreSQL и TCP/IP"]
        hyps = ["используем PostgreSQL и TCP/IP"]
        result = _subset_metrics(refs, hyps, latin_tokens)
        assert result["wer"] == pytest.approx(0.0)

    def test_wer_above_one_is_not_misrepresented_as_recall(self):
        """При вставках WER > 1 метрика остаётся WER, без отрицательного recall."""
        result = _subset_metrics(["15"], ["15 16 17"], number_tokens)
        assert result["wer"] > 1.0
        assert "recall" not in result


class TestWerEndToEnd:
    async def test_main_async_with_fake_asr(self, tmp_path: Path, monkeypatch):
        """Настоящий main_async: идеальный ответ с числами и латиницей даёт WER 0."""
        # Создаём два фейковых WAV
        texts = {
            "r_001.wav": "встреча в 15:30",
            "m_001.wav": "используем PostgreSQL и TCP/IP",
        }
        hyps = {
            "r_001.wav": "встреча в 15:30",
            "m_001.wav": "используем PostgreSQL и TCP/IP",
        }
        for name in texts:
            pcm = np.zeros(16000, dtype=np.float32)
            pcm16 = (pcm * 32767).astype("<i2")
            buf = io.BytesIO()
            with wave.open(buf, "wb") as w:
                w.setnchannels(1)
                w.setsampwidth(2)
                w.setframerate(16000)
                w.writeframes(pcm16.tobytes())
            (tmp_path / name).write_bytes(buf.getvalue())

        manifest = tmp_path / "manifest.tsv"
        manifest.write_text(
            "\n".join(f"{name}\t{texts[name]}" for name in texts),
            encoding="utf-8",
        )

        import asr_wer

        class FakeAsr:
            def __init__(self, mapping):
                self.mapping = mapping
                self.counter = 0

            async def transcribe(self, wav: bytes, **kwargs):
                idx = self.counter
                self.counter += 1
                return FakeResp(self.mapping[idx])

        fake = FakeAsr([hyps[name] for name in texts])
        monkeypatch.setattr(asr_wer, "AsrClient", lambda **kwargs: fake)

        import argparse

        args = argparse.Namespace(
            manifest=str(manifest),
            base_url="http://fake",
            timeout=30.0,
        )
        result = await asr_wer.main_async(args)
        assert result is not None
        assert result["samples"] == 2
        assert result["errors"] == 0
        assert result["wer"] == pytest.approx(0.0, abs=1e-6)
        # Числа и латиница из исходных строк: «15:30» и «3,5» не слипаются
        assert result["numbers"]["wer"] == pytest.approx(0.0)
        assert result["latin"]["wer"] == pytest.approx(0.0)
        assert result["channels"]["remote"]["samples"] == 1
        assert result["channels"]["remote"]["errors"] == 0
        assert result["channels"]["remote"]["wer"] == pytest.approx(0.0)
        assert result["channels"]["remote"]["cer"] == pytest.approx(0.0)
        assert result["channels"]["remote"]["numbers"]["tokens"] == 2
        assert result["channels"]["remote"]["latin"] is None
        assert result["channels"]["mic"]["samples"] == 1
        assert result["channels"]["mic"]["errors"] == 0
        assert result["channels"]["mic"]["wer"] == pytest.approx(0.0)
        assert result["channels"]["mic"]["cer"] == pytest.approx(0.0)
        assert result["channels"]["mic"]["numbers"] is None
        assert result["channels"]["mic"]["latin"]["tokens"] == 2

    async def test_channel_errors_do_not_shift_samples(self, tmp_path, monkeypatch):
        """Ошибка первого remote не приписывает следующую фразу другому каналу."""
        import argparse
        import asr_wer

        for name in ("r_001.wav", "m_001.wav"):
            (tmp_path / name).write_bytes(b"fake wav")
        manifest = tmp_path / "manifest.tsv"
        manifest.write_text(
            "r_001.wav\tэталон собеседника\nm_001.wav\tэталон пользователя\n",
            encoding="utf-8",
        )

        class FakeAsr:
            def __init__(self):
                self.calls = 0

            async def transcribe(self, wav: bytes, **kwargs):
                self.calls += 1
                if self.calls == 1:
                    raise RuntimeError("fake error")
                return FakeResp("эталон пользователя")

        monkeypatch.setattr(asr_wer, "AsrClient", lambda **kwargs: FakeAsr())
        args = argparse.Namespace(manifest=str(manifest), base_url="http://fake", timeout=1.0)
        result = await asr_wer.main_async(args)
        assert result["samples"] == 1
        assert result["errors"] == 1
        assert result["channels"]["remote"]["samples"] == 0
        assert result["channels"]["remote"]["errors"] == 1
        assert result["channels"]["remote"]["wer"] is None
        assert result["channels"]["remote"]["cer"] is None
        assert result["channels"]["mic"]["samples"] == 1
        assert result["channels"]["mic"]["errors"] == 0
        assert result["channels"]["mic"]["wer"] == pytest.approx(0.0)
