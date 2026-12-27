"""Контекст финальных реплик только в памяти одной сессии."""

from __future__ import annotations

from collections import deque
from collections.abc import Callable
from dataclasses import dataclass, field

# Служебный источник «реплики»: отметка пропуска аудио (задача 11), не речь.
GAP_SOURCE = "gap"


@dataclass(slots=True)
class FinalUtterance:
    utterance_id: str
    source: str
    text: str = ""  # заполняется ASR, в журнал не выводится
    t_start: int = 0
    t_end: int = 0
    # Только для собранного вопроса (задача 16): ID первой реплики группы.
    # Не участвует в сравнении; у обычных реплик контекста — None.
    group_first_id: str | None = field(default=None, compare=False)


def format_line(item: FinalUtterance) -> str:
    """Строка расшифровки для подсказки модели: «Вы: …», «Собеседник: …» или отметка пропуска."""
    if item.source == GAP_SOURCE:
        return item.text
    return f"{'Вы' if item.source == 'mic' else 'Собеседник'}: {item.text}"


class SessionContext:
    """Окно около 3–4 тыс. токенов: приближение 3,5 символа на токен.

    Реплики лежат в порядке времени начала (t_start): после досылки звука
    после обрыва реплики двух каналов могут быть распознаны не по порядку.
    Вытесняемые из окна реплики передаются в on_evict (фоновое резюме, задача 11).
    """

    def __init__(
        self,
        max_chars: int = 14_000,
        on_evict: Callable[[FinalUtterance], None] | None = None,
    ) -> None:
        self.max_chars = max_chars
        self.on_evict = on_evict
        self._items: deque[FinalUtterance] = deque()
        self._by_id: dict[str, FinalUtterance] = {}
        self.size = 0

    def add(self, item: FinalUtterance) -> None:
        items = self._items
        index = len(items)
        # Почти всегда реплика новейшая: поиск места с конца делает вставку O(1).
        while index > 0 and items[index - 1].t_start > item.t_start:
            index -= 1
        if index == len(items):
            items.append(item)
        else:
            items.insert(index, item)
        self._by_id[item.utterance_id] = item
        # Оценка учитывает служебные обозначения канала, но не попадает в логи.
        self.size += len(item.text) + len(item.source) + 2
        while self._items and self.size > self.max_chars:
            removed = self._items.popleft()
            self._by_id.pop(removed.utterance_id, None)
            self.size -= len(removed.text) + len(removed.source) + 2
            if self.on_evict is not None:
                self.on_evict(removed)

    @property
    def items(self) -> tuple[FinalUtterance, ...]:
        return tuple(self._items)

    def clear(self) -> None:
        self._items.clear()
        self._by_id.clear()
        self.size = 0

    def __len__(self) -> int:
        return len(self._items)
