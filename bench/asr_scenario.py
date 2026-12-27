"""Диалоговый сценарий для симуляции двух каналов (asr_realtime.py).

Подпункт плана: PLAN.md «Этап 0 → Нагрузка» — 20-минутный тест двух потоков
в реальном режиме. Сценарий детерминирован (сид генератора): собеседник говорит
фразы переменной длины с паузами, «Вы» отвечаете короткими репликами.
"""

from __future__ import annotations

import random
from dataclasses import dataclass


@dataclass
class Utterance:
    """Одна реплика: канал, момент начала и длительность речи (с, от старта разговора)."""

    channel: str  # "remote" | "self"
    start_sec: float
    speech_sec: float
    phrase: str

    @property
    def end_sec(self) -> float:
        return self.start_sec + self.speech_sec


# Реплики «Вы» — короткие ответы, имитируют пользователя.
SELF_PHRASES = [
    "да конечно давайте так и сделаем",
    "хорошо я посмотрю и вернусь к вам",
    "согласен давайте назначим встречу",
    "не совсем понял можете повторить",
    "уточните пожалуйста сроки поставки",
    "спасибо я записал все детали",
    "давайте тогда в пятницу в десять утра",
    "хорошо отправьте мне письмом документы",
    "понял вас жду подтверждения",
    "нет пока вопросов спасибо большое",
]

# Реплики собеседника — из фикстур (если их нет, используются заглушки).
REMOTE_FALLBACK = [
    "у нас есть несколько вариантов по срокам",
    "двадцать пятое число подходит вам",
    "встреча назначена на пятнадцать тридцать",
    "мы используем PostgreSQL и ClickHouse",
    "стоимость будет сто пятьдесят тысяч рублей",
    "напоминаю что дедлайн двадцать восьмое декабря",
    "скиньте пожалуйста ссылку на документацию",
    "давайте обсудим условия договора",
    "позвоните мне после обеда пожалуйста",
    "вам удобно будет созвониться завтра утром",
]


class DialogueScenario:
    """Генерирует диалог двух каналов на общей шкале времени.

    Реплики «Вы» по умолчанию ставятся в паузы между репликами собеседника;
    только доля `overlap_ratio` перебивает его (start внутри речи remote).
    Внутри одного канала наложений нет (один микрофон, VAD не даёт говорить
    самому с собой). Финальный таймлайн упорядочен по start_sec.
    """

    def __init__(
        self,
        duration_sec: float,
        phrases: list[str] | None = None,
        seed: int = 42,
        # Паузы между репликами собеседника, с
        remote_pause_range: tuple[float, float] = (0.8, 2.5),
        self_pause_range: tuple[float, float] = (1.2, 3.0),
        # Целевая доля реплик «Вы», перебивающих собеседника (0 ≤ ratio < 1)
        overlap_ratio: float = 0.2,
    ) -> None:
        self.duration_sec = duration_sec
        self.phrases = phrases or (REMOTE_FALLBACK + SELF_PHRASES)
        self.seed = seed
        self.remote_pause_range = remote_pause_range
        self.pause_range = self_pause_range
        self.overlap_ratio = overlap_ratio

    def generate(self) -> list[Utterance]:
        rng = random.Random(self.seed)
        remote = self._channel_schedule(rng, "remote", self.remote_pause_range, self._remote_speech_len)
        self_ut = self._channel_schedule(rng, "self", self.pause_range, lambda r: r.uniform(1.0, 3.0))
        # Исходный канал self уже непересекающийся. Реплики за duration
        # отбрасываем, а не сдвигаем назад/вперёд.
        placed_self = [u for u in self_ut if u.start_sec < self.duration_sec]
        # В паузе оставляем только действительно неперебивающие реплики.
        # Непоместившиеся отбрасываются, а не сдвигаются.
        pauses = [
            u
            for u in placed_self
            if not any(a.start_sec < u.start_sec < a.end_sec for a in remote)
        ]
        interruptions = [u for u in placed_self if u not in pauses]
        rng.shuffle(interruptions)
        n_overlap = round(len(pauses) * self.overlap_ratio / (1.0 - self.overlap_ratio))
        final_self = list(pauses)
        for u in interruptions[:n_overlap]:
            # Внутри канала self наложений нет: пересекающиеся реплики пропускаем.
            if any(
                u.start_sec < other.end_sec and other.start_sec < u.end_sec
                for other in final_self
            ):
                continue
            final_self.append(u)
        utterances = sorted(remote + final_self, key=lambda u: u.start_sec)
        return utterances

    def _channel_schedule(
        self,
        rng: random.Random,
        channel: str,
        pause_range: tuple[float, float],
        speech_len_fn,
    ) -> list[Utterance]:
        utterances: list[Utterance] = []
        clock = rng.uniform(0.5, 1.5)  # не все начинают говорить в нулевую секунду
        phrases = SELF_PHRASES if channel == "self" else self.phrases
        while clock < self.duration_sec:
            speech = speech_len_fn(rng)
            pause = rng.uniform(*pause_range)
            clock += pause
            if clock >= self.duration_sec:
                break
            utterances.append(Utterance(channel, clock, speech, rng.choice(phrases)))
            clock += speech
        return utterances

    @staticmethod
    def _remote_speech_len(rng: random.Random) -> float:
        """Длина реплики собеседника: преимущественно короткие, до 12 с."""
        r = rng.random()
        if r < 0.6:
            return rng.uniform(1.0, 3.0)  # короткая
        if r < 0.85:
            return rng.uniform(3.0, 5.0)  # средняя
        if r < 0.97:
            return rng.uniform(5.0, 8.0)  # длинная
        return rng.uniform(8.0, 12.0)  # очень длинная
