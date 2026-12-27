"""Тесты чистой логики замеров: общие помощники и нормализация текста.

Проверяемые пункты:
- tasks/01 п.7 — unit-тесты на чистую логику (нормализация текста для WER);
- PLAN.md «Этап 0 → Живой звук» — нормализация приводит эталон и гипотезу
  к сопоставимому виду (регистр, ё/е, пунктуация).
"""

import sys
from pathlib import Path

import numpy as np
import pytest

sys.path.insert(0, str(Path(__file__).resolve().parent.parent.parent / "bench"))

from asr_common import make_wav_bytes, percentile, p50, p95, stats  # noqa: E402
from asr_text import latin_tokens, normalize_text, number_tokens  # noqa: E402


class TestNormalizeText:
    def test_lowercase(self):
        assert normalize_text("Привет Мир") == "привет мир"

    def test_yo_to_e(self):
        # ё и Ё приводятся к е
        assert normalize_text("Ёлка ещё") == "елка еще"

    def test_punctuation_removed(self):
        assert normalize_text("Привет, мир! Как дела?") == "привет мир как дела"

    def test_russian_quotes_and_dash_removed(self):
        assert normalize_text("«цитата» — тире… №1") == "цитата тире 1"

    def test_multiple_spaces_collapsed(self):
        assert normalize_text("а   б\t\nв") == "а б в"

    def test_empty(self):
        assert normalize_text("") == ""


class TestNumberTokens:
    def test_simple_numbers(self):
        assert number_tokens("сто 150 тысяч 12,5") == ["150", "12.5"]

    def test_no_numbers(self):
        assert number_tokens("без чисел здесь") == []

    def test_integer_and_fraction(self):
        assert number_tokens("в 15:30 и 3.14") == ["15", "30", "3.14"]


class TestLatinTokens:
    def test_latin_preserved(self):
        assert latin_tokens("мы используем PostgreSQL") == ["postgresql"]

    def test_latin_with_digits_and_symbols(self):
        assert latin_tokens("через TCP/IP и C++ v2.0") == ["tcp/ip", "c", "v2.0"]

    def test_cyrillic_words_excluded(self):
        # Смешанный токен с кириллицей не считается латиницей
        assert latin_tokens("слово Word ещё") == ["word"]


class TestPercentiles:
    def test_known_values(self):
        values = [1.0, 2.0, 3.0, 4.0, 5.0, 6.0, 7.0, 8.0, 9.0, 10.0]
        assert percentile(values, 50) == pytest.approx(5.5)
        assert p50(values) == pytest.approx(5.5)
        assert p95(values) == pytest.approx(9.55)

    def test_empty(self):
        assert p50([]) != p50([])  # nan
        assert stats([])["p95"] != stats([])["p95"]

    def test_single(self):
        assert p95([3.0]) == 3.0

    def test_stats_keys(self):
        s = stats([1.0, 2.0, 3.0])
        assert set(s) == {"min", "mean", "p50", "p95", "max"}
        assert s["min"] == 1.0 and s["max"] == 3.0


class TestMakeWavBytes:
    def test_valid_wav_header(self):
        pcm = np.zeros(1600, dtype=np.float32)
        data = make_wav_bytes(pcm)
        assert data[:4] == b"RIFF"
        assert data[8:12] == b"WAVE"

    def test_clipping_no_overflow(self):
        pcm = np.array([2.0, -2.0, 0.5], dtype=np.float32)  # за пределами [-1, 1]
        data = make_wav_bytes(pcm)
        assert len(data) > 44  # заголовок + кадры
