"""Нормализация текста для WER/CER.

Подпункт плана: PLAN.md «Этап 0. Живой звук» — доля ошибок на размеченных фразах
и отдельные метрики по числам/латинице. Нормализация приводит эталон и гипотезу
к сопоставимому виду: регистр, ё/е, пунктуация, множественные пробелы.
"""

from __future__ import annotations

import re
import string

_PUNCT_TABLE = str.maketrans("", "", string.punctuation + "«»„“”‘’—–…№")
_SPACES_RE = re.compile(r"\s+")
# Токенизация ДО удаления пунктуации: '/' и '.' часть терминов (TCP/IP, v2.0),
# '+' не входит, т.к. 'c++' после удаления пунктуации станет 'c'.
LATIN_TOKEN_RE = re.compile(r"[A-Za-z][A-Za-z0-9./_-]*")
NUMBER_TOKEN_RE = re.compile(r"-?\d+(?:[.,]\d+)?")
CYRILLIC_RE = re.compile(r"[А-Яа-яЁё]")


def normalize_text(text: str) -> str:
    """Регистр нижний, ё→е, убрана пунктуация, пробелы схлопнуты."""
    text = text.lower().replace("ё", "е")
    text = text.translate(_PUNCT_TABLE)
    return _SPACES_RE.sub(" ", text).strip()


def contains_cyrillic(word: str) -> bool:
    return bool(CYRILLIC_RE.search(word))


def latin_tokens(text: str) -> list[str]:
    """Токены-латиница из исходного текста (до удаления пунктуации), в нижнем регистре."""
    return [t.lower() for t in LATIN_TOKEN_RE.findall(text) if not contains_cyrillic(t)]


def number_tokens(text: str) -> list[str]:
    """Числовые токены из исходного текста; дробный разделитель унифицирован в '.'."""
    return [t.replace(",", ".") for t in NUMBER_TOKEN_RE.findall(text)]
