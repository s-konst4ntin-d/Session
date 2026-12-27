"""Hotkey и автоответ: группа вопроса, потоковая генерация, поиск и отмена."""

from __future__ import annotations

import asyncio
import logging
import re
import time
from collections import OrderedDict
from collections.abc import Awaitable, Callable
from dataclasses import dataclass, field

from .auto_header import AutoFormatInvalid, AutoHeaderParser
from .context import GAP_SOURCE, FinalUtterance, SessionContext
from .llm import DetailsChunk, LlmEmpty, LlmError, ShortAnswerClient
from .protocol import (
    AnswerCancelled,
    AnswerDelta,
    AnswerDone,
    AnswerStarted,
    Error,
    RequestAnswer,
    RetrySearch,
    SearchStatus,
    SetOutputs,
    Sources,
)
from .search import SearchOutcome, SearchUnavailable

logger = logging.getLogger(__name__)
Send = Callable[[dict], Awaitable[None]]

# Задача 09b: короткие реплики собеседника, на которые отвечать не нужно.
SHORT_REPLIES = frozenset(
    {"ага", "угу", "понятно", "так", "да", "хорошо", "ясно", "ладно", "окей", "ок"}
)
SHORT_REPLY_MAX_WORDS = 2
# Задача 09b: запрос поиска для горячей клавиши — текст группы вопроса, ≤200 символов.
HOTKEY_SEARCH_QUERY_MAX_CHARS = 200
# Задача 15: сообщение при сбое только подробностей (краткий ответ уже выдан).
DETAILS_UNAVAILABLE = "Подробности временно недоступны"


def _normalized_words(text: str) -> list[str]:
    """Слова в нижнем регистре без пунктуации; «ё» приравнена к «е»."""
    return re.findall(r"\w+", text.lower().replace("ё", "е"), re.UNICODE)


def is_short_reply(text: str) -> bool:
    """«Ага», «понятно», «так, да»: не более двух слов, все из списка."""
    words = _normalized_words(text)
    return 0 < len(words) <= SHORT_REPLY_MAX_WORDS and set(words) <= SHORT_REPLIES


def hotkey_search_query(text: str) -> str:
    """Хвост текста группы (вопрос обычно в конце) до 200 символов по границе слова."""
    text = " ".join(text.split())
    if len(text) <= HOTKEY_SEARCH_QUERY_MAX_CHARS:
        return text
    tail = text[-HOTKEY_SEARCH_QUERY_MAX_CHARS:]
    if not text[-HOTKEY_SEARCH_QUERY_MAX_CHARS - 1].isspace() and " " in tail:
        tail = tail.split(" ", 1)[1]
    return tail


# Задача 16.3: запасной путь поиска (включается ANSWER_SEARCH_FALLBACK, по умолчанию выключен).
FALLBACK_SEARCH_MIN_WORDS = 6
# Конструкции, которые сами по себе просят факты.
_FALLBACK_CONSTRUCTION_RE = re.compile(
    r"\b(?:приведи(?:те)? примеры|что такое|как работает|как работают)\b"
)
# Просьбы рассказать/объяснить/привести: срабатывают только вместе с предметным словом.
_FALLBACK_ASK_RE = re.compile(r"\b(?:приведи(?:те)?|расскаж(?:и|ите)|объясни(?:те)?)\b")
# Предметные слова (право, нормативка, статистика). «Закон» — только с падежными
# окончаниями, чтобы не ловить «закончил/закончишь».
_FALLBACK_TOPIC_RE = re.compile(
    r"\b(?:закон(?:а|у|ом|е|ы|ов|ам|ами|ах)?|законодательств\w*|законн\w*|кодекс\w*"
    r"|судебн\w*|суд(?:а|у|ом|е|ы|ов)?|нормативн\w*|норм(?:а|ы|у|е|ами)|статистик\w*)\b"
)


def needs_search_fallback(text: str) -> bool:
    """Фактический вопрос по тексту группы: поиск нужен, даже если модель отказалась.

    Не короче FALLBACK_SEARCH_MIN_WORDS слов и либо конструкция «что такое/как
    работает/приведите примеры», либо предметное слово (закон, суд, нормы,
    статистика…) вместе с просьбой «расскажите/объясните/приведите» или знаком «?».
    Бытовые вопросы и короткие реплики поиск не запускают.
    """
    normalized = " ".join(_normalized_words(text))
    if len(normalized.split()) < FALLBACK_SEARCH_MIN_WORDS:
        return False
    if _FALLBACK_CONSTRUCTION_RE.search(normalized):
        return True
    if _FALLBACK_TOPIC_RE.search(normalized) is None:
        return False
    return "?" in text or _FALLBACK_ASK_RE.search(normalized) is not None


# Задача 18: граница вопроса по смыслу. Просьбы/команды (в любой позиции фразы).
_REQUEST_VERB_RE = re.compile(
    r"\b(?:приведи(?:те)?|расскаж(?:и|ите)|объясни(?:те)?|опиши(?:те)?|назови(?:те)?"
    r"|поясни(?:те)?|перечисли(?:те)?|скажи(?:те)?|подскажи(?:те)?|раскрой(?:те)?"
    r"|сформулируй(?:те)?|охарактеризуй(?:те)?|докажи(?:те)?|сравни(?:те)?)\b"
)
_REQUEST_VERB_WORD_RE = re.compile(_REQUEST_VERB_RE.pattern.replace(r"\b", ""))
# Вопросительные слова в начале предложения. «Когда/как/что/где/кто/чем/сколько…»
# сюда НЕ входят: без «?» они чаще открывают повествовательное предложение
# («Когда мы проектировали…», «Что касается…», «Как только…», «Где-то год назад…»), а
# при сомнении реплика — не вопрос. С «?» такая реплика вопрос по общему правилу.
_STRONG_QUESTION_START_WORDS = frozenset({"почему", "зачем", "отчего"})
# Союзы в начале предложения не мешают определить вопрос.
_LEADING_CONJUNCTIONS = frozenset({"а", "и", "но", "ну", "тогда"})
# Первое слово реплики, которое присоединяет её к предыдущему вопросу.
_CONTINUATION_START_WORDS = frozenset(
    {"и", "также", "дополнительно", "еще", "плюс", "причем", "или", "либо", "например", "кроме"}
)
_CONTINUATION_PAIRS = frozenset(
    {
        ("а", "также"), ("а", "еще"), ("то", "есть"), ("при", "этом"), ("в", "том"), ("ну", "и"),
        ("обратите", "внимание"), ("обрати", "внимание"), ("имейте", "в"), ("имей", "в"),
    }
)
# Просьбы-уточнения, которые не считаются вопросом, но продолжают его.
_CONTINUATION_VERBS = frozenset({"учти", "учтите", "учитывайте", "помните", "помни"})
# Запинки и вводные слова: реплика только из них не открывает новый вопрос.
_FILLER_WORDS = frozenset(
    {
        "ну", "вот", "значит", "э", "ээ", "эээ", "эм", "м", "мм", "ммм", "гм", "смотрите",
        "итак", "короче", "в", "общем", "как", "бы", "это", "самое", "типа", "так", "да",
        "слушайте", "скажем", "собственно", "ладно", "хорошо",
    }
)
# Междометия и вводные слова, которые можно отбросить в начале реплики.
_LEADING_FILLERS = frozenset(
    {"ну", "вот", "значит", "э", "ээ", "эээ", "эм", "м", "мм", "ммм", "гм", "итак", "короче",
     "слушайте", "смотрите"}
)
# Предложение с «почему/зачем/отчего»/«что такое» в начале считается вопросом, если
# в нём не меньше стольких слов («Почему.», «Зачем.» — запинки, а не вопрос).
_QUESTION_START_MIN_WORDS = 3
# Сколько первых слов просматривается в поиске просьбы-продолжения («Пожалуйста, приведите…»).
_CONTINUATION_REQUEST_WORDS = 3


def is_question_like(text: str) -> bool:
    """Реплика-вопрос или просьба (задача 18); при сомнении — не вопрос.

    Вопрос: «?» в тексте; слова-просьбы «приведите/расскажите/объясните/…» в любом
    месте; «что такое» либо «почему/зачем/отчего» в начале предложения (не короче
    3 слов, ведущие «а/и/но/ну» не считаются). Повествовательные предложения с
    «когда/как/что/где/кто…» в начале без «?» вопросом не считаются; слова с дефисом
    («где-то», «кто-то», «почему-то») не разбиваются на части.
    """
    if "?" in text:
        return True
    if _REQUEST_VERB_RE.search(" ".join(_normalized_words(text))):
        return True
    for sentence in re.split(r"[.!…]+", text):
        words = re.findall(r"[\w-]+", sentence.lower().replace("ё", "е"), re.UNICODE)
        while words and words[0] in _LEADING_CONJUNCTIONS:
            words.pop(0)
        if len(words) >= _QUESTION_START_MIN_WORDS and (
            words[0] in _STRONG_QUESTION_START_WORDS or words[:2] == ["что", "такое"]
        ):
            return True
    return False


def is_continuation_phrase(text: str) -> bool:
    """Реплика продолжает предыдущий вопрос, а не начинает новый (задача 18).

    Признаки: начинается со строчной буквы, с присоединяющего слова («и», «а также»,
    «дополнительно», «и ещё», «кроме того», «в том числе», «при этом»…), с просьбы
    («приведите…») либо состоит только из запинок/вводных слов. При сомнении
    реплика считается продолжением: лучше склеить лишнее, чем потерять часть вопроса.
    """
    first_letter = next((char for char in text if char.isalpha()), None)
    if first_letter is None or first_letter.islower():
        return True
    words = _normalized_words(text)
    if not words or all(word in _FILLER_WORDS for word in words):
        return True
    # Ведущие запинки («Ну, и ещё…», «Значит, приведите…») не мешают признакам ниже.
    while len(words) > 1 and words[0] in _LEADING_FILLERS:
        words.pop(0)
    if words[0] in _CONTINUATION_START_WORDS or tuple(words[:2]) in _CONTINUATION_PAIRS:
        return True
    return any(
        word in _CONTINUATION_VERBS or _REQUEST_VERB_WORD_RE.fullmatch(word)
        for word in words[:_CONTINUATION_REQUEST_WORDS]
    )


# Задача 19.1: реплика «Вы» поверх речи собеседника и эхо не разрывают вопрос.
# Допуск по краям: пересечение mic с речью remote не длиннее этого не считается.
MIC_OVERLAP_TOLERANCE_US = 500_000
# Задача 11: пропуск аудио дольше этого закрывает текущий вопрос.
GAP_CLOSES_QUESTION_US = 4_000_000
# Эхо: окно соседних реплик remote вокруг реплики mic, доля совпавших слов и
# минимальные размеры (слова короче 3 букв — служебные, на совпадение не влияют).
ECHO_WINDOW_US = 15_000_000
ECHO_MIN_SHARE = 0.5
ECHO_MIN_WORD_CHARS = 3
ECHO_MIN_WORDS = 2


def overlap_us(start: int, end: int, intervals: list[tuple[int, int]]) -> int:
    """Суммарная длина пересечения [start, end] с объединением интервалов (мкс)."""
    total = 0
    cursor = start
    for begin, finish in sorted(intervals):
        begin = max(begin, cursor)
        finish = min(finish, end)
        if finish > begin:
            total += finish - begin
            cursor = finish
    return total


def is_echo(mic: FinalUtterance, items: tuple[FinalUtterance, ...]) -> bool:
    """Текст mic в значительной части повторяет соседние реплики собеседника.

    Берутся слова mic длиной не меньше ECHO_MIN_WORD_CHARS (нормализация как в
    _normalized_words); если их меньше ECHO_MIN_WORDS — это не эхо. Эхо, когда не
    меньше ECHO_MIN_SHARE этих слов встречается в репликах remote, пересекающихся
    с окном mic ± ECHO_WINDOW_US.
    """
    words = [word for word in _normalized_words(mic.text) if len(word) >= ECHO_MIN_WORD_CHARS]
    if len(words) < ECHO_MIN_WORDS:
        return False
    remote_words: set[str] = set()
    for item in items:
        if (
            item.source == "remote"
            and item.t_end >= mic.t_start - ECHO_WINDOW_US
            and item.t_start <= mic.t_end + ECHO_WINDOW_US
        ):
            remote_words.update(_normalized_words(item.text))
    return sum(word in remote_words for word in words) / len(words) >= ECHO_MIN_SHARE


@dataclass(slots=True)
class AnswerRequest:
    request: RequestAnswer
    created_at: float = field(default_factory=time.monotonic)
    utterance: FinalUtterance | None = None
    started_utterance_id: str | None = None
    task: asyncio.Task | None = None
    terminal: dict | None = None
    terminal_sent: bool = False
    # Время (monotonic) последнего терминального события: нужно, чтобы после
    # возобновления сессии повторить то, что клиент мог не получить (задача 11).
    terminal_at: float | None = None
    deltas: list[str] = field(default_factory=list)
    detail_deltas: list[str] = field(default_factory=list)
    short: str = ""
    short_ready: bool = False
    trigger: str = "hotkey"
    search_query: str = ""
    search_outcome: SearchOutcome | None = None
    search_task: asyncio.Task | None = None
    search_status: str | None = None
    search_started_sent: bool = False
    without_sources: bool = False
    corrected: bool = False
    details_running: bool = False
    retrying: bool = False
    retry_terminal: dict | None = None
    retry_cancelled: bool = False
    short_finished: asyncio.Event = field(default_factory=asyncio.Event)


class AnswerManager:
    """Одна активная генерация на сессию; история терминалов ограничена."""

    def __init__(
        self,
        session_id: str,
        context: SessionContext,
        client: ShortAnswerClient,
        send: Send,
        *,
        history_limit: int = 64,
        wait_final_s: float = 2.0,
        question_max_chars: int = 4000,
        question_continue_s: float = 4.0,
        question_max_span_s: float = 120.0,
        monologue_min_interval_s: float = 10.0,
        clock: Callable[[], float] = time.monotonic,
        search_fallback: bool = False,
        remote_needs_wait: Callable[[], bool] | None = None,
        wait_remote_final: Callable[[], Awaitable[None]] | None = None,
        remote_speech: Callable[[], list[tuple[int, int]]] | None = None,
        search_client=None,
        short_output: bool = True,
        details_output: bool = False,
        auto_answer: bool = False,
        summary: Callable[[], str] | None = None,
    ) -> None:
        self.session_id = session_id
        self.context = context
        # Задача 11: текущее резюме ранее сказанного (пусто, пока его нет).
        self.summary = summary or (lambda: "")
        self.client = client
        self.send = send
        self.history_limit = history_limit
        self.wait_final_s = wait_final_s
        self.question_max_chars = question_max_chars
        # Задача 16: окно продолжения вопроса после уже выданного ответа.
        self.question_continue_us = round(question_continue_s * 1_000_000)
        # Задача 18: мягкий предел длины группы по времени речи (0 — без предела).
        # Только защита от бесконечного монолога: начало вопроса не отбрасывается,
        # при превышении группа закрывается и следующие реплики начинают новую.
        self.question_max_span_us = round(question_max_span_s * 1_000_000)
        # Задача 18: автоответ на монолог (группа без вопросов) не чаще этого
        # интервала по часам сервера; clock подменяется в тестах.
        self.monologue_min_interval_s = monologue_min_interval_s
        self._clock = clock
        self._last_auto_started: float | None = None
        # Первая реплика группы, на которую последний раз запускали автоответ:
        # троттлинг монолога относится только к перезапуску той же группы.
        self._last_auto_first_id: str | None = None
        # Отложенный запуск для последней фразы, пропущенной троттлингом.
        self._deferred_task: asyncio.Task | None = None
        # Задача 16.3: запасной поиск по словам, по умолчанию выключен.
        self.search_fallback = search_fallback
        self.remote_needs_wait = remote_needs_wait or (lambda: False)
        self.wait_remote_final = wait_remote_final
        # Задача 19.1: интервалы речи remote по VAD (t_start, t_end в мкс), в том числе
        # сегменты без текста и идущая сейчас речь; None — только финальные реплики.
        self.remote_speech = remote_speech or (lambda: [])
        self.search_client = search_client
        self.short_output = short_output
        self.details_output = details_output
        self.auto_answer = auto_answer
        self.requests: OrderedDict[str, AnswerRequest] = OrderedDict()
        self.active: AnswerRequest | None = None
        self.closed = False
        self._auto_counter = 0
        # Граница группы вопроса: последняя remote-реплика, на которую уже
        # отправлен answer_done с непустым кратким ответом (задача 09b).
        self._answered_id: str | None = None
        # Первая реплика группы, на которую отвечено: нужна, чтобы продолжение
        # вопроса в окне question_continue_s собиралось с её начала (задача 16).
        self._answered_start_id: str | None = None
        self.auto_answer_format_failures_total = 0
        self.auto_headers_total = 0
        self.auto_headers_valid_total = 0

    def _remember(self, entry: AnswerRequest) -> None:
        self.requests[entry.request.request_id] = entry
        self.requests.move_to_end(entry.request.request_id)
        while len(self.requests) > self.history_limit:
            request_id, old = self.requests.popitem(last=False)
            if old is self.active:
                self.requests[request_id] = old
                self.requests.move_to_end(request_id)
                break

    @staticmethod
    def _significant_mic(item: FinalUtterance) -> bool:
        words = re.findall(r"[\w-]+", item.text.lower().replace("ё", "е"), re.UNICODE)
        return len(words) >= 2 and not set(words) <= {"угу", "ага", "да", "так"}

    def _mic_breaks_question(
        self,
        mic: FinalUtterance,
        items: tuple[FinalUtterance, ...],
        note: Callable[[str], None],
    ) -> bool:
        """Значимая реплика «Вы» закрывает вопрос, только если это не речь поверх
        собеседника и не эхо его слов (задача 19.1).

        Перекрытие: пересечение интервала mic с речью remote (финальные реплики,
        все сегменты VAD remote, включая распознанные пустыми, и идущая сейчас речь)
        длиннее MIC_OVERLAP_TOLERANCE_US. Реплика в паузе собеседника вопрос закрывает.
        """
        if not self._significant_mic(mic):
            return False
        intervals = [(item.t_start, item.t_end) for item in items if item.source == "remote"]
        intervals.extend(self.remote_speech())
        if overlap_us(mic.t_start, mic.t_end, intervals) > MIC_OVERLAP_TOLERANCE_US:
            note("перекрытие игнорировано")
            return False
        if is_echo(mic, items):
            note("эхо игнорировано")
            return False
        note("значимая реплика Вы")
        return True

    @staticmethod
    def _index_of(items: tuple[FinalUtterance, ...], utterance_id: str | None) -> int:
        if utterance_id is None:
            return -1
        return next(
            (index for index, item in enumerate(items) if item.utterance_id == utterance_id), -1
        )

    def _is_continuation(
        self,
        items: tuple[FinalUtterance, ...],
        natural_start: int,
        answered_index: int,
        end: int,
        note: Callable[[str], None] = lambda reason: None,
    ) -> bool:
        """Новые реплики продолжают уже отвеченный вопрос (задачи 16 и 18).

        Условия: после отвеченной реплики нет значимой реплики «Вы»
        (естественное начало группы не позже отвеченной), а первая не короткая
        реплика собеседника началась не позже question_continue_s после конца
        отвеченной (по времени захвата, а не по часам сервера: задержки ASR и
        модели не сдвигают окно). Короткие реплики продолжением не считаются.
        Задача 18: если отвеченная группа уже содержит вопрос/просьбу (закрыта),
        окно действует только для реплики-продолжения («и ещё…», «приведите…»);
        несвязанная фраза, даже в пределах окна, начинает новый вопрос.
        """
        if self.question_continue_us <= 0 or answered_index < 0 or natural_start > answered_index:
            return False
        first_new = next(
            (
                item
                for item in items[answered_index + 1 : end + 1]
                if item.source == "remote" and not is_short_reply(item.text)
            ),
            None,
        )
        if first_new is None:
            return False
        if first_new.t_start - items[answered_index].t_end > self.question_continue_us:
            note("пауза")
            return False
        answered_start = max(natural_start, self._index_of(items, self._answered_start_id))
        answered_group = [
            item for item in items[answered_start : answered_index + 1] if item.source == "remote"
        ]
        if any(
            is_question_like(item.text) for item in answered_group
        ) and not is_continuation_phrase(first_new.text):
            note("новый вопрос")
            return False
        return True

    def _close_on_question(
        self, group: list[FinalUtterance], note: Callable[[str], None]
    ) -> list[FinalUtterance]:
        """Группа закрывается на реплике-вопросе (задача 18).

        Если в накопленной группе уже есть вопрос/просьба, а очередная реплика
        собеседника не его продолжение, она начинает новую группу. Короткие
        реплики («ага») группу не закрывают и не открывают. Пока вопроса нет,
        запинки и паузы группу не закрывают, начало никогда не отбрасывается;
        единственное исключение — мягкий предел длины (question_max_span_s):
        группа закрывается, следующая реплика открывает новую.
        """
        current: list[FinalUtterance] = []
        has_question = False
        for item in group:
            if is_short_reply(item.text):
                current.append(item)
                continue
            if (
                current
                and self.question_max_span_us > 0
                and item.t_end - current[0].t_start > self.question_max_span_us
            ):
                note("лимит длины")
                current = []
                has_question = False
            elif current and has_question and not is_continuation_phrase(item.text):
                note("новый вопрос")
                current = []
                has_question = False
            current.append(item)
            has_question = has_question or is_question_like(item.text)
        return current

    def _question_group(
        self,
        items: tuple[FinalUtterance, ...],
        *,
        after_answered: bool = True,
        reasons: list[str] | None = None,
    ) -> list[FinalUtterance]:
        """Последние remote после содержательного mic и после отвеченной реплики.

        after_answered=False игнорирует границу отвеченного вопроса: так горячая
        клавиша повторяет ответ, когда новых реплик собеседника нет. Причины
        закрытия группы (без текста) дописываются в reasons для лога.
        """
        note = reasons.append if reasons is not None else (lambda reason: None)
        end = next(
            (index for index in range(len(items) - 1, -1, -1) if items[index].source == "remote"),
            None,
        )
        if end is None:
            return []
        start = end
        while start > 0:
            previous = items[start - 1]
            if previous.source == "mic":
                if self._mic_breaks_question(previous, items, note):
                    break
                start -= 1
                continue
            if (
                previous.source == GAP_SOURCE
                and previous.t_end - previous.t_start > GAP_CLOSES_QUESTION_US
            ):
                # Задача 11: часть речи не записана — вопрос до пропуска закрыт.
                note("пропуск аудио")
                break
            start -= 1
        answered_index = self._index_of(items, self._answered_id)
        continuation = after_answered and self._is_continuation(
            items, start, answered_index, end, note
        )
        if continuation:
            # Задача 16: продолжение отвеченного вопроса — группа с начала
            # отвеченной группы. Потерянный (вытесненный) ID начала даёт -1,
            # тогда берётся естественное начало.
            start = max(start, self._index_of(items, self._answered_start_id))
        elif after_answered:
            # Вытесненный из контекста ID даёт -1: все оставшиеся реплики новее.
            start = max(start, answered_index + 1)
        group = [
            item
            for index, item in enumerate(items[start : end + 1], start)
            if item.source == "remote"
            # В продолжении «ага» после ответа не входит в целевой текст.
            and not (continuation and index > answered_index and is_short_reply(item.text))
        ]
        if after_answered and not continuation:
            # «Ага» между отвеченным вопросом и новым не входит в целевой текст.
            while group and is_short_reply(group[0].text):
                group.pop(0)
        if not group:
            return []
        group = self._close_on_question(group, note)
        selected: list[FinalUtterance] = []
        chars = 0
        for item in reversed(group):
            added = len(item.text) + (1 if selected else 0)
            if selected and chars + added > self.question_max_chars:
                # Единственное, что ещё отбрасывает начало группы (ANSWER_QUESTION_MAX_CHARS).
                note("лимит символов")
                break
            selected.append(item)
            chars += added
        selected.reverse()
        return selected

    def _find_utterance(
        self,
        request: RequestAnswer,
        *,
        grouped_explicit: bool = False,
        reasons: list[str] | None = None,
    ) -> FinalUtterance | None:
        items = self.context.items
        if request.utterance_id is not None and not grouped_explicit:
            return next(
                (
                    item
                    for item in items
                    if item.utterance_id == request.utterance_id and item.source == "remote"
                ),
                None,
            )
        group = self._question_group(items, reasons=reasons)
        if not group and not grouped_explicit:
            # Горячая клавиша — явная просьба: без новых реплик повторяет ответ
            # на последнюю группу (протокол §3.1), а не отвечает ошибкой.
            group = self._question_group(items, after_answered=False, reasons=reasons)
        if not group:
            return None
        return self._merge_group(group)

    def _log_group_reasons(
        self, reasons: list[str], utterance: FinalUtterance, request_id: str | None = None
    ) -> None:
        """INFO: почему группа закрыта (без текста реплик)."""
        if not reasons:
            return
        logger.info(
            "Граница группы вопроса: причины=%s длительность_с=%.1f request=%s",
            ",".join(dict.fromkeys(reasons)),
            (utterance.t_end - utterance.t_start) / 1_000_000,
            request_id or "-",
        )

    @staticmethod
    def _merge_group(group: list[FinalUtterance]) -> FinalUtterance:
        first, last = group[0], group[-1]
        return FinalUtterance(
            utterance_id=last.utterance_id,
            source="remote",
            text=" ".join(item.text.strip() for item in group if item.text.strip()),
            t_start=first.t_start,
            t_end=last.t_end,
            group_first_id=first.utterance_id,
        )

    async def _emit(self, entry: AnswerRequest, event: dict) -> bool:
        """Резервирует terminal до await; sent появляется только после send.

        Session.send ошибки сокета не пробрасывает (оборванное подключение), поэтому
        terminal_sent=True не значит «клиент получил»: для оборванной связи терминал
        повторяется после возобновления по terminal_at (recent_terminals). Исключение
        из send — отмена задачи или собственный send у AnswerManager в тестах.
        """
        if entry.terminal is not None:
            return False
        entry.terminal = event
        entry.terminal_sent = False
        entry.terminal_at = time.monotonic()
        try:
            await self.send(event)
        except BaseException:
            # Отмена/ошибка отправки не оставляет ложный терминал выполненным.
            if entry.terminal is event:
                entry.terminal = None
                entry.terminal_sent = False
            raise
        entry.terminal_sent = True
        return True

    def recent_terminals(self, since: float) -> list[dict]:
        """Терминальные события, выданные не раньше since (monotonic), по порядку выдачи.

        Нужны после возобновления сессии: клиент мог не получить событие, отправленное
        перед обрывом или во время него. Повтор безопасен: клиент игнорирует дубликаты.
        """
        entries = [
            entry
            for entry in self.requests.values()
            if entry.terminal is not None
            and entry.terminal_at is not None
            and entry.terminal_at >= since
        ]
        entries.sort(key=lambda entry: entry.terminal_at or 0.0)
        return [entry.terminal for entry in entries if entry.terminal is not None]

    def _summary_kwargs(self) -> dict[str, str]:
        """Резюме передаётся клиенту модели только непустым (задача 11)."""
        summary = self.summary()
        return {"summary": summary} if summary else {}

    async def _error(self, request_id: str, code: str, message: str, retryable: bool) -> dict:
        event = Error(
            session_id=self.session_id,
            request_id=request_id,
            code=code,
            message=message,
            retryable=retryable,
        )
        data = event.model_dump(mode="json", exclude_none=True)
        await self.send(data)
        return data

    async def _start_entry(self, entry: AnswerRequest) -> None:
        self.active = entry
        self._remember(entry)
        entry.task = asyncio.create_task(
            self._generate(entry),
            name=f"answer-{self.session_id}-{entry.request.request_id}",
        )

    async def _cancel_background_searches(self, except_entry: AnswerRequest | None = None) -> None:
        # Активная генерация отменяется только cancel_active: здесь отменяются
        # лишь поиски уже завершённых записей, чтобы finally не выпустил их done.
        cancelled = [
            entry for entry in self.requests.values()
            if entry is not except_entry and entry is not self.active
            and entry.search_task is not None and not entry.search_task.done()
        ]
        for entry in cancelled:
            if entry.retrying:
                entry.retry_cancelled = True
        tasks = [entry.search_task for entry in cancelled]
        for task in tasks:
            task.cancel()
        if tasks:
            await asyncio.gather(*tasks, return_exceptions=True)

    async def handle(self, request: RequestAnswer) -> None:
        request_id = request.request_id
        existing = self.requests.get(request_id)
        if existing is not None:
            if existing.request != request:
                await self._error(
                    request_id,
                    "duplicate_request",
                    "request_id уже использован с другим содержимым",
                    False,
                )
                return
            if existing.terminal_sent and existing.terminal is not None:
                # Replay повторяет только фактически отправленный ранее терминал.
                await self.send(existing.terminal)
            return
        if self.closed or self.context is None:
            return
        explicit = (
            self._find_utterance(request) if request.utterance_id is not None else None
        )
        if request.utterance_id is not None and explicit is None:
            await self._error(
                request_id, "utterance_not_found", "Нет финальной реплики собеседника", False
            )
            return
        active = self.active
        if active is not None:
            preliminary = self._find_utterance(request)
            if request.utterance_id is None:
                active_id = (
                    active.utterance.utterance_id
                    if active.utterance is not None
                    else active.started_utterance_id
                )
                # Hotkey без ID всегда сравнивает новую последнюю remote-группу
                # с активной: новый вопрос вытесняет даже уже идущую генерацию.
                same_target = (
                    active.request.utterance_id is None
                    and preliminary is not None
                    and preliminary.utterance_id == active_id
                )
            else:
                active_id = (
                    active.utterance.utterance_id
                    if active.utterance is not None
                    else active.started_utterance_id
                )
                same_target = request.utterance_id == active_id
            if same_target and active.trigger == "hotkey":
                await self._error(
                    request_id, "request_in_progress", "Ответ для реплики уже формируется", True
                )
                return
        entry = AnswerRequest(request=request, utterance=explicit)
        await self._cancel_background_searches()
        self._remember(entry)
        if active is not None:
            # Сначала отмена старого ID, затем started нового; существующий terminal неизменен.
            await self.cancel_active(reason="superseded", emit=True)
        self.active = entry
        entry.task = asyncio.create_task(
            self._generate(entry), name=f"answer-{self.session_id}-{request_id}"
        )

    async def set_outputs(self, outputs: SetOutputs) -> None:
        """Отключённые части не генерируются; выключение auto отменяет его работу."""
        disable_auto = self.auto_answer and not outputs.auto_answer
        self.short_output = outputs.short or outputs.voice
        self.details_output = outputs.details
        self.auto_answer = outputs.auto_answer
        logger.info(
            "Выходы ответа: short=%s details=%s voice=%s auto_answer=%s",
            outputs.short, outputs.details, outputs.voice, outputs.auto_answer,
        )
        if disable_auto and self.active is not None and self.active.trigger == "auto":
            await self.cancel_active(reason="superseded", emit=True)
        if not self.details_output and self.active is not None:
            # Поиск не требуется ни для одного включённого вывода.
            await self._cancel_search(self.active, emit=True)

    async def handle_auto_final(self, utterance_id: str) -> None:
        """Вызывается после context.add, поэтому медленный send не влияет на группу."""
        if not self.auto_answer or self.closed or self.context is None:
            return
        items = self.context.items
        final = next((item for item in reversed(items) if item.utterance_id == utterance_id), None)
        if final is not None and is_short_reply(final.text):
            # «Ага/понятно» никогда не запускает Kimi и не вытесняет идущий
            # автоответ; ответ на уже отвеченный вопрос остаётся на экране.
            logger.info(
                "Автоответ пропущен: короткая реплика собеседника: utterance=%s", utterance_id
            )
            return
        reasons: list[str] = []
        target = self._question_group(items, reasons=reasons)
        if not target or target[-1].utterance_id != utterance_id:
            return
        target_utterance = self._merge_group(target)
        self._log_group_reasons(reasons, target_utterance)
        if (
            self._answered_start_id is not None
            and target[0].utterance_id == self._answered_start_id
            and len(target) > 1
        ):
            logger.info(
                "Продолжение вопроса: фраз=%d, прежний ответ заменяется: utterance=%s",
                len(target),
                utterance_id,
            )
        active = self.active
        if active is not None and active.trigger == "auto":
            if active.request.utterance_id == utterance_id:
                return
            if active.utterance is not None and active.utterance.utterance_id == utterance_id:
                return
        if active is not None and active.trigger == "hotkey":
            # Hotkey приоритетнее auto, в том числе пока он ждёт remote-финал
            # и ещё не выбрал utterance. Новый вопрос его не вытесняет.
            return
        now = self._clock()
        if (
            self.monologue_min_interval_s > 0
            and self._last_auto_started is not None
            and target[0].utterance_id == self._last_auto_first_id
            and now - self._last_auto_started < self.monologue_min_interval_s
            and not any(is_question_like(item.text) for item in target)
        ):
            # Задача 18: монолог (лекция, видео) без вопросов не перезапускает
            # автоответ на ту же группу чаще, чем раз в monologue_min_interval_s.
            # Фраза не теряется: запуск откладывается до конца интервала, при
            # новой фразе отложенный запуск заменяется (нужна только последняя).
            delay = self.monologue_min_interval_s - (now - self._last_auto_started)
            logger.info(
                "Автоответ отложен: монолог без вопросов, до запуска %.1f с: utterance=%s",
                delay,
                utterance_id,
            )
            self._schedule_deferred(utterance_id, delay)
            return
        self._cancel_deferred()
        self._last_auto_started = now
        self._last_auto_first_id = target[0].utterance_id
        self._auto_counter += 1
        request = RequestAnswer(
            session_id=self.session_id,
            request_id=f"r_auto_{self._auto_counter:08d}",
            utterance_id=utterance_id,
        )
        entry = AnswerRequest(
            request=request,
            utterance=target_utterance,
            trigger="auto",
        )
        await self._cancel_background_searches()
        self._remember(entry)
        if active is not None:
            await self.cancel_active(reason="superseded", emit=True)
        await self._start_entry(entry)

    def _cancel_deferred(self) -> None:
        task = self._deferred_task
        self._deferred_task = None
        if task is not None and task is not asyncio.current_task() and not task.done():
            task.cancel()

    def _schedule_deferred(self, utterance_id: str, delay: float) -> None:
        self._cancel_deferred()
        self._deferred_task = asyncio.create_task(
            self._run_deferred(utterance_id, delay),
            name=f"auto-deferred-{self.session_id}",
        )

    async def _run_deferred(self, utterance_id: str, delay: float) -> None:
        try:
            await asyncio.sleep(max(delay, 0.0))
            self._deferred_task = None
            # Группа пересчитывается: запуск идёт, только если фраза всё ещё последняя.
            await self.handle_auto_final(utterance_id)
        except asyncio.CancelledError:
            raise
        except Exception as exc:
            logger.warning("Отложенный автоответ: ошибка класс=%s", type(exc).__name__)

    async def retry_search(self, request: RetrySearch) -> None:
        entry = self.requests.get(request.request_id)
        if entry is None or not entry.search_query:
            await self._error(
                request.request_id,
                "invalid_state",
                "Для запроса нет поиска",
                False,
            )
            return
        if (
            entry.terminal is None
            or entry.terminal.get("type") != "answer_done"
            or not entry.terminal_sent
            or not entry.short_ready
            or entry.search_status not in ("failed", "empty")
        ):
            # Повтор возможен только после фактически отправленного ответа и
            # завершившегося поиска. Ошибка/отмена/генерация не меняют terminal.
            await self._error(
                request.request_id,
                "invalid_state",
                "Повтор поиска доступен после answer_done и failed/empty",
                False,
            )
            return
        if entry.search_task is not None and not entry.search_task.done():
            await self._error(
                request.request_id,
                "request_in_progress",
                "Поиск уже выполняется",
                True,
            )
            return
        if not self.details_output:
            await self._error(
                request.request_id,
                "invalid_state",
                "Подробности отключены",
                False,
            )
            return
        entry.detail_deltas.clear()
        entry.corrected = False
        entry.without_sources = False
        entry.retrying = True
        entry.retry_cancelled = False
        if entry.terminal is not None:
            entry.retry_terminal = entry.terminal
            entry.terminal = None
            entry.terminal_sent = False
        entry.search_task = asyncio.create_task(
            self._search_and_details(entry),
            name=f"search-retry-{self.session_id}-{request.request_id}",
        )

    async def wait_idle(self) -> None:
        # Берём ссылки после уступки event loop: search_task появляется только
        # после разбора AUTO/1 и может ещё не существовать на момент вызова.
        await asyncio.sleep(0)
        active = self.active
        tasks = []
        if active is not None:
            if active.task is not None:
                tasks.append(active.task)
            if active.search_task is not None:
                tasks.append(active.search_task)
        else:
            tasks.extend(
                entry.search_task for entry in self.requests.values()
                if entry.search_task is not None
            )
        if tasks:
            await asyncio.gather(*tasks, return_exceptions=True)
        # Поиск создаётся из генерации; после её завершения проверяем появившийся
        # task повторно, не полагаясь на мгновенный снимок до await.
        if active is not None and active.search_task is not None and not active.search_task.done():
            await asyncio.gather(active.search_task, return_exceptions=True)

    def _can_emit(self, entry: AnswerRequest) -> bool:
        return not self.closed and entry.terminal is None and self.active is entry

    async def _prepare(self, entry: AnswerRequest) -> FinalUtterance | None:
        preliminary = self._find_utterance(
            entry.request, grouped_explicit=entry.trigger == "auto"
        ) or (entry.utterance if entry.trigger == "auto" else None)
        needs_wait = entry.trigger == "hotkey" and entry.request.utterance_id is None and (
            preliminary is None or self.remote_needs_wait()
        )
        if preliminary is None and not needs_wait:
            return None
        if needs_wait and preliminary is None and self.wait_remote_final is None:
            return None
        if needs_wait and self.wait_remote_final is not None and self.wait_final_s > 0:
            if preliminary is not None:
                started = AnswerStarted(
                    session_id=self.session_id,
                    request_id=entry.request.request_id,
                    utterance_id=preliminary.utterance_id,
                    trigger=entry.trigger,
                )
                # Пока идёт ожидание, ID обозначает последнюю доступную часть;
                # ответ строится уже на полной собранной группе.
                await self.send(started.model_dump(mode="json", exclude_none=True))
                entry.started_utterance_id = preliminary.utterance_id
            # Первый финал сессии ещё не имеет валидного ID: started уйдёт сразу
            # после его появления, фиктивный идентификатор не создаётся.
            try:
                async with asyncio.timeout(self.wait_final_s):
                    await self.wait_remote_final()
            except TimeoutError:
                logger.info(
                    "Ожидание финала remote ограничено: request=%s таймаут_мс=%d",
                    entry.request.request_id,
                    round(self.wait_final_s * 1000),
                )
        reasons: list[str] = []
        utterance = self._find_utterance(
            entry.request, grouped_explicit=entry.trigger == "auto", reasons=reasons
        ) or preliminary
        if utterance is None:
            return None
        if entry.trigger == "hotkey":
            self._log_group_reasons(reasons, utterance, entry.request.request_id)
        entry.utterance = utterance
        if entry.started_utterance_id is None:
            started = AnswerStarted(
                session_id=self.session_id,
                request_id=entry.request.request_id,
                utterance_id=utterance.utterance_id,
                trigger=entry.trigger,
            )
            await self.send(started.model_dump(mode="json", exclude_none=True))
            entry.started_utterance_id = utterance.utterance_id
        return utterance

    def _can_work(self, entry: AnswerRequest) -> bool:
        return not self.closed and (self.active is entry or entry.retrying)

    async def _delta(self, entry: AnswerRequest, part: str, piece: str) -> None:
        if not self._can_work(entry):
            return
        deltas = entry.deltas if part == "short" else entry.detail_deltas
        deltas.append(piece)
        event = AnswerDelta(
            session_id=self.session_id,
            request_id=entry.request.request_id,
            part=part,
            seq=len(deltas) - 1,
            delta=piece,
        )
        await self.send(event.model_dump(mode="json", exclude_none=True))

    async def _search_status(
        self,
        entry: AnswerRequest,
        status: str,
        *,
        message: str | None = None,
        query: bool = False,
    ) -> None:
        if not self._can_work(entry):
            return
        entry.search_status = status
        values = {
            "session_id": self.session_id,
            "request_id": entry.request.request_id,
            "status": status,
        }
        if query:
            values["query"] = entry.search_query
        if message is not None:
            values["message"] = message
        event = SearchStatus(**values)
        await self.send(event.model_dump(mode="json", exclude_none=True))

    async def _cancel_search(self, entry: AnswerRequest, *, emit: bool) -> None:
        task = entry.search_task
        if task is None or task.done():
            return
        entry.details_running = False
        if emit and self.active is entry and entry.search_started_sent:
            # Это подтверждение уже выполняемой отмены, а не новая работа после
            # terminal: событие допустимо и сразу после LLM-ошибки.
            entry.search_status = "cancelled"
            await self.send(SearchStatus(
                session_id=self.session_id,
                request_id=entry.request.request_id,
                status="cancelled",
            ).model_dump(mode="json", exclude_none=True))
        task.cancel()
        await asyncio.gather(task, return_exceptions=True)

    async def _search_and_details(self, entry: AnswerRequest) -> None:
        """Поиск идёт параллельно short; details запускаются только после него."""
        if self.search_client is None or not self.details_output:
            return
        request_id = entry.request.request_id
        was_retry = entry.retrying
        try:
            await self._search_status(entry, "started", query=True)
            entry.search_started_sent = True
            if self.closed:
                return
            search_started = time.monotonic()
            outcome = await self.search_client.search(entry.search_query)
            if self.closed or not self._can_work(entry):
                return
            entry.search_outcome = outcome
            entry.without_sources = False
            status = "completed" if outcome.items else "empty"
            logger.info(
                "Поиск завершён: request=%s статус=%s источников=%d поиск_мс=%d от_финала_мс=%d",
                request_id,
                status,
                len(outcome.items),
                round((time.monotonic() - search_started) * 1000),
                round((time.monotonic() - entry.created_at) * 1000),
            )
            await self._search_status(entry, status)
            await self.send(Sources(
                session_id=self.session_id,
                request_id=request_id,
                items=outcome.items,
            ).model_dump(mode="json", exclude_none=True))
            if not self.details_output:
                return
            entry.details_running = True
            if not entry.short_ready:
                if self.closed or not self._can_work(entry) or entry.terminal is not None:
                    return
                await entry.short_finished.wait()
            if not entry.short_ready:
                return
            sources = [
                {
                    **item.model_dump(mode="json"),
                    "text": outcome.pages.get(item.url, ""),
                }
                for item in outcome.items
            ]
            # Задача 15: один автоматический повтор вызова подробностей при
            # сбое шлюза (5xx, 400 «text content is empty»), если клиенту ещё
            # не ушёл ни один символ подробностей.
            for attempt in range(2):
                stream = self.client.stream_details(
                    self.context.items,
                    entry.utterance,
                    entry.short,
                    sources,
                    **self._summary_kwargs(),
                )
                text = ""
                try:
                    async for chunk in stream:
                        if isinstance(chunk, DetailsChunk):
                            if chunk.corrected is not None:
                                entry.corrected = chunk.corrected
                            piece = chunk.text
                        else:
                            piece = chunk
                        if piece:
                            if not text:
                                logger.info(
                                    "Первая дельта подробностей: request=%s от_финала_мс=%d",
                                    request_id,
                                    round((time.monotonic() - entry.created_at) * 1000),
                                )
                            text += piece
                            await self._delta(entry, "details", piece)
                    if not text.strip():
                        raise LlmEmpty
                    logger.info(
                        "Подробности готовы: request=%s символов=%d corrected=%s от_финала_мс=%d",
                        request_id,
                        len(text),
                        entry.corrected,
                        round((time.monotonic() - entry.created_at) * 1000),
                    )
                    break
                except LlmError as exc:
                    if attempt == 0 and exc.transient and not text:
                        logger.warning(
                            "Подробности: сбой шлюза, один повтор: request=%s класс=%s статус=%s",
                            request_id, type(exc).__name__, exc.status,
                        )
                        entry.corrected = False
                        continue
                    raise
                finally:
                    await stream.aclose()
        except asyncio.CancelledError:
            if entry.retry_cancelled:
                entry.retrying = False
                if entry.search_started_sent:
                    entry.search_status = "cancelled"
                    await self.send(SearchStatus(
                        session_id=self.session_id,
                        request_id=request_id,
                        status="cancelled",
                    ).model_dump(mode="json", exclude_none=True))
                if entry.retry_terminal is not None:
                    # Повтор отменён: клиенту и replay возвращаются прежние полные
                    # details, а не обрезанные дельты незавершённого повтора.
                    entry.terminal = entry.retry_terminal
                    entry.terminal_sent = True
                    await self.send(entry.terminal)
            raise
        except SearchUnavailable:
            logger.warning("Поиск недоступен: request=%s", request_id)
            entry.without_sources = True
            await self._search_status(
                entry, "failed", message="Поиск временно недоступен"
            )
            await self._error(
                request_id, "search_unavailable", "Поиск временно недоступен", True
            )
            if (self.active is entry or entry.retrying) and entry.terminal is None:
                await self._finish(entry)
        except LlmError as exc:
            logger.warning(
                "Ошибка подробностей: request=%s класс=%s статус=%s",
                request_id, type(exc).__name__, exc.status,
            )
            # Задача 15: краткий ответ уже показан (подробности ждут short_ready).
            # Сбой подробностей не должен выглядеть как «Модель ответа недоступна»:
            # клиент получает ту же пару, что и при сбое поиска (search_status=failed
            # и error search_unavailable, который не переводит ответ в ошибку), а
            # answer_done уходит с without_sources=true и retryable-повтором.
            entry.without_sources = True
            await self._search_status(entry, "failed", message=DETAILS_UNAVAILABLE)
            await self._error(request_id, "search_unavailable", DETAILS_UNAVAILABLE, True)
            if (self.active is entry or entry.retrying) and entry.terminal is None:
                await self._finish(entry)
        except Exception as exc:
            logger.warning(
                "Неожиданная ошибка поиска/подробностей: request=%s класс=%s",
                request_id,
                type(exc).__name__,
            )
            entry.without_sources = True
            await self._search_status(entry, "failed", message="Поиск временно недоступен")
            await self._error(
                request_id, "search_unavailable", "Поиск временно недоступен", True
            )
            if (self.active is entry or entry.retrying) and entry.terminal is None:
                await self._finish(entry)
        finally:
            entry.details_running = False
            if not was_retry:
                entry.search_started_sent = False
            # cancel_active уже установил terminal: внешняя отмена не должна
            # превращаться в запоздалый answer_done из этого finally.
            if (
                (self.active is entry or entry.retrying)
                and entry.terminal is None
                and entry.short_ready
            ):
                await self._finish(entry)
            entry.retrying = False
            if self.active is entry and entry.terminal is not None:
                self.active = None

    async def _finish(self, entry: AnswerRequest) -> None:
        if not self._can_work(entry):
            return
        if entry.retrying:
            entry.terminal = None
            entry.terminal_sent = False
        if entry.search_task is not None and not entry.search_task.done():
            current = asyncio.current_task()
            if entry.search_task is not current and (self.details_output or entry.details_running):
                return
        if not entry.short_ready:
            return
        details = "".join(entry.detail_deltas)
        values = {
            "session_id": self.session_id,
            "request_id": entry.request.request_id,
            "short": entry.short,
            "corrected": entry.corrected,
            "without_sources": entry.without_sources,
        }
        if details:
            values["details"] = details
        terminal = AnswerDone(**values).model_dump(mode="json", exclude_none=True)
        if await self._emit(entry, terminal) and entry.short.strip() and entry.utterance is not None:
            # Последующие реплики собеседника образуют новую группу вопроса.
            items = self.context.items
            new_index = self._index_of(items, entry.utterance.utterance_id)
            if new_index >= 0 and new_index >= self._index_of(items, self._answered_id):
                self._answered_id = entry.utterance.utterance_id
                self._answered_start_id = (
                    entry.utterance.group_first_id or entry.utterance.utterance_id
                )
            logger.info(
                "Ответ выдан: request=%s триггер=%s подробности=%s от_финала_мс=%d",
                entry.request.request_id,
                entry.trigger,
                bool(details),
                round((time.monotonic() - entry.created_at) * 1000),
            )

    async def _generate(self, entry: AnswerRequest) -> None:
        request_id = entry.request.request_id
        visible_text = ""
        first_delta_at: float | None = None
        started_at = time.monotonic()
        stream = None
        try:
            utterance = await self._prepare(entry)
            if utterance is None:
                error = Error(
                    session_id=self.session_id,
                    request_id=request_id,
                    code="utterance_not_found",
                    message="Нет финальной реплики собеседника",
                    retryable=False,
                ).model_dump(mode="json", exclude_none=True)
                await self._emit(entry, error)
                return
            context = self.context.items
            # Резюме берётся один раз: обновление во время ответа его не меняет.
            summary_kwargs = self._summary_kwargs()
            if entry.trigger == "auto":
                parser = AutoHeaderParser()
                body_started = False
                format_failed = False
                for attempt in range(2):
                    chunks: list[str] = []
                    parser = AutoHeaderParser()
                    body_started = False
                    self.auto_headers_total += 1
                    if not self._can_emit(entry):
                        return
                    if attempt and entry.search_task is not None:
                        # Пустое тело повторяет весь вызов: прежний search/details
                        # завершается до нового, параллельного дубля не возникает.
                        await self._cancel_search(entry, emit=True)
                        entry.search_outcome = None
                    stream = self.client.stream_auto(context, utterance, **summary_kwargs)
                    try:
                        async for piece in stream:
                            if not self._can_emit(entry):
                                return
                            header, body = parser.feed(piece)
                            if header is not None:
                                self.auto_headers_valid_total += 1
                                self._log_decision(entry, header)
                                if not header.needs_answer:
                                    # Закрытие async generator ниже прерывает HTTP-
                                    # поток сразу после валидного LF отказа.
                                    await self._cancel_not_needed(entry)
                                    return
                                fallback_query = ""
                                if (
                                    self.search_fallback
                                    and not header.needs_search
                                    and self.details_output
                                    and self.search_client is not None
                                    and needs_search_fallback(utterance.text)
                                ):
                                    # Задача 16.3: быстрые модели занижают needs_search на
                                    # фактических вопросах — запрос берётся из текста группы.
                                    fallback_query = hotkey_search_query(utterance.text)
                                    logger.info(
                                        "Запасной поиск по тексту группы: request=%s запрос_символов=%d",
                                        request_id,
                                        len(fallback_query),
                                    )
                                if (header.needs_search and self.details_output) or fallback_query:
                                    entry.search_query = (
                                        header.search_query if header.needs_search else fallback_query
                                    )
                                    entry.search_task = asyncio.create_task(
                                        self._search_and_details(entry),
                                        name=f"search-{self.session_id}-{request_id}",
                                    )
                            if not body:
                                continue
                            if not body_started:
                                body = body.lstrip(" \t\r\n")
                                if body:
                                    body_started = True
                            if not body:
                                continue
                            if self.short_output:
                                if first_delta_at is None:
                                    first_delta_at = time.monotonic()
                                    logger.info(
                                        "Первый answer_delta: request=%s триггер=%s от_финала_мс=%d",
                                        request_id,
                                        entry.trigger,
                                        round((first_delta_at - entry.created_at) * 1000),
                                    )
                                chunks.append(body)
                                visible_text += body
                                entry.short = visible_text
                                await self._delta(entry, "short", body)
                            else:
                                chunks.append(body)
                                visible_text += body
                                entry.short = visible_text
                        header = parser.finish()
                        if not header.needs_answer:
                            if not parser.body_started:
                                self.auto_headers_valid_total += 1
                                self._log_decision(entry, header)
                            await self._cancel_not_needed(entry)
                            return
                        if visible_text.strip():
                            break
                        if attempt == 0:
                            logger.info("Пустое тело AUTO/1, один повтор: request=%s", request_id)
                        else:
                            raise LlmEmpty
                    except AutoFormatInvalid:
                        format_failed = True
                        visible_text = ""
                        entry.short = ""
                        entry.deltas.clear()
                        if attempt == 1:
                            break
                    finally:
                        await stream.aclose()
                        stream = None
                if format_failed and not visible_text.strip():
                    self.auto_answer_format_failures_total += 1
                    logger.warning(
                        "Некорректный AUTO/1 после повтора: request=%s метрика=%d",
                        request_id,
                        self.auto_answer_format_failures_total,
                    )
                    await self._cancel_not_needed(entry)
                    return
            else:
                if self.details_output and self.search_client is not None:
                    # Задача 09b: при включённых «Подробностях» горячая клавиша тоже
                    # ищет; краткий ответ идёт первым, details ждут short в
                    # _search_and_details. Короткого вызова Kimi для запроса нет.
                    query = hotkey_search_query(utterance.text)
                    if query:
                        entry.search_query = query
                        logger.info(
                            "Поиск для горячей клавиши: request=%s запрос_символов=%d",
                            request_id,
                            len(query),
                        )
                        entry.search_task = asyncio.create_task(
                            self._search_and_details(entry),
                            name=f"search-{self.session_id}-{request_id}",
                        )
                for attempt in range(2):
                    chunks: list[str] = []
                    if not self._can_emit(entry):
                        return
                    stream = self.client.stream(context, utterance, **summary_kwargs)
                    try:
                        async for piece in stream:
                            if not self._can_emit(entry):
                                return
                            if not piece.strip() and not visible_text.strip():
                                # Начальные whitespace не порождают answer_delta и не
                                # считаются видимым ответом перед empty retry.
                                continue
                            if first_delta_at is None:
                                first_delta_at = time.monotonic()
                                logger.info(
                                    "Первый answer_delta: request=%s триггер=%s от_финала_мс=%d",
                                    request_id,
                                    entry.trigger,
                                    round((first_delta_at - entry.created_at) * 1000),
                                )
                            chunks.append(piece)
                            visible_text += piece
                            entry.short = visible_text
                            if self.short_output:
                                await self._delta(entry, "short", piece)
                        full_text = "".join(chunks)
                        if full_text.strip():
                            break
                        if attempt == 0:
                            logger.info("Пустой ответ LLM, выполняется один повтор: request=%s", request_id)
                    except LlmEmpty:
                        if attempt == 0:
                            continue
                        raise
                    finally:
                        # Закрываем именно этот async generator, включая cancel/error/retry.
                        await stream.aclose()
                        stream = None
            if not visible_text.strip():
                raise LlmEmpty
            if not self._can_emit(entry):
                return
            entry.short_ready = True
            entry.short_finished.set()
            await self._finish(entry)
        except asyncio.CancelledError:
            if self.active is entry and entry.terminal is None:
                await self._cancel_search(entry, emit=False)
            raise
        except LlmError as exc:
            if not self._can_emit(entry):
                return
            error = Error(
                session_id=self.session_id,
                request_id=request_id,
                code=exc.code,
                message=exc.message,
                retryable=True,
            ).model_dump(mode="json", exclude_none=True)
            await self._emit(entry, error)
            await self._cancel_search(entry, emit=True)
            logger.warning("Ошибка LLM: request=%s класс=%s", request_id, type(exc).__name__)
        except Exception as exc:
            if not self._can_emit(entry):
                return
            error = Error(
                session_id=self.session_id,
                request_id=request_id,
                code="llm_unavailable",
                message="Модель ответа недоступна",
                retryable=True,
            ).model_dump(mode="json", exclude_none=True)
            await self._emit(entry, error)
            await self._cancel_search(entry, emit=True)
            logger.warning(
                "Неожиданная ошибка LLM: request=%s класс=%s", request_id, type(exc).__name__
            )
        finally:
            entry.short_finished.set()
            if stream is not None:
                await stream.aclose()
            if (
                self.active is entry
                and not (
                    entry.short_ready
                    and entry.terminal is None
                    and entry.search_task is not None
                    and not entry.search_task.done()
                    and (self.details_output or entry.details_running)
                )
            ):
                self.active = None
            logger.info(
                "Генерация ответа завершена: request=%s дельт=%d задержка_мс=%d",
                request_id,
                len(entry.deltas),
                round((time.monotonic() - started_at) * 1000),
            )

    def _log_decision(self, entry: AnswerRequest, header) -> None:
        """Решение классификатора AUTO/1; запрос поиска — только длина."""
        logger.info(
            "Решение автоответа: request=%s needs_answer=%s needs_search=%s "
            "запрос_символов=%d (поиск %s) от_финала_мс=%d",
            entry.request.request_id,
            header.needs_answer,
            header.needs_search,
            len(header.search_query),
            "включён" if self.details_output else "выключен настройкой",
            round((time.monotonic() - entry.created_at) * 1000),
        )

    async def _cancel_not_needed(self, entry: AnswerRequest) -> None:
        if not self._can_emit(entry):
            return
        terminal = AnswerCancelled(
            session_id=self.session_id,
            request_id=entry.request.request_id,
            reason="not_needed",
        ).model_dump(mode="json", exclude_none=True)
        await self._emit(entry, terminal)
        if entry.search_task is not None:
            await self._cancel_search(entry, emit=False)

    async def cancel_active(self, *, reason: str = "stop", emit: bool = True) -> None:
        """stop: событие отмены до закрытия WS, затем отмена HTTP-потока."""
        active = self.active
        if active is None:
            return
        if active.terminal is not None:
            # Terminal уже зарезервирован: его send нельзя отменять или заменять
            # cancelled. Новый request не создаёт второй terminal старого ID.
            self.active = None
            return
        if active.terminal is None:
            if emit and active.search_task is not None and not active.search_task.done():
                await self._search_status(active, "cancelled")
            terminal = AnswerCancelled(
                session_id=self.session_id,
                request_id=active.request.request_id,
                reason=reason,
            ).model_dump(mode="json", exclude_none=True)
            if emit:
                await self._emit(active, terminal)
            else:
                # Во время close отправлять нельзя, но запрос помечается отменённым,
                # чтобы завершающий поток не выпустил delta/done/error.
                active.terminal = terminal
        self.active = None
        await self._cancel_search(active, emit=emit)
        if active.task is not None:
            active.task.cancel()
            await asyncio.gather(active.task, return_exceptions=True)
        # Вытесненный запрос сохраняется в истории для replay, но все его фоновые
        # задачи завершены и больше не могут выпускать поисковые события.

    async def close(self, *, reason: str = "stop") -> None:
        if self.closed:
            return
        self.closed = True
        self._cancel_deferred()
        await self.cancel_active(reason=reason, emit=False)
        tasks = [
            entry.search_task for entry in self.requests.values()
            if entry.search_task is not None and not entry.search_task.done()
        ]
        for task in tasks:
            task.cancel()
        if tasks:
            await asyncio.gather(*tasks, return_exceptions=True)
        self.requests.clear()
        self.context = None  # type: ignore[assignment]
