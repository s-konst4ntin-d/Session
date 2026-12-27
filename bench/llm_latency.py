#!/usr/bin/env python3
"""Замер задержек Kimi через OpenAI-совместимый шлюз (задача 02).

Закрывает пункты плана:
- PLAN.md «Этап 0. Kimi»: доступность kimi-k3, TTFT и скорость генерации,
  p50/p95 на 30 запросах;
- PLAN.md «Этап 2. Автоответ»: структурированный результат
  (needs_answer/question/needs_search/search_query), доля корректного JSON;
- задача 04b: подтверждение модели ответа на 20 запросах и режим «один вызов».

Режимы:
  --mode short   — 30 кратких ответов (системная подсказка + контекст диалога
                   2–3 тыс. токенов + вопрос, ответ 1–3 предложения, потоково);
  --mode struct  — те же 30 вопросов со структурированным результатом
                   (response_format=json_object, если шлюз поддерживает);
  --mode compare — короткий прогон (--count, по умолчанию 10) для списка
                   моделей --models (данные для решения пользователя);
  --mode onecall — один потоковый вызов «служебный заголовок + краткий ответ»
                   (черновой формат задачи 04b, не протокол задачи 04);
  --mode models  — только GET /v1/models.

Ключ API читается из AI_API_KEY (переменная окружения, .env через compose).
Ключ никуда не выводится и не сохраняется.

Примеры:
  uv run --group bench python ../bench/llm_latency.py --mode models
  uv run --group bench python ../bench/llm_latency.py --mode short \\
      --out ../reports/stage0/llm_short.json
"""

from __future__ import annotations

import argparse
import asyncio
import json
import os
import sys
import time
from dataclasses import dataclass, field
from pathlib import Path

import httpx

sys.path.insert(0, str(Path(__file__).resolve().parent))
from asr_common import stats  # общие p50/p95 из задачи 01

DEFAULT_BASE = "https://llm-gateway.example.com/v1"
DEFAULT_MODEL = "kimi-k3"
DEFAULT_COMPARE = ["kimi-k3", "kimi-k2.8"]

# Системная подсказка краткого ответа (PLAN.md «Этап 1. Подготовка ответа»).
SYSTEM_SHORT = (
    "Ты — помощник во время звонка. По транскрипту разговора отвечай на "
    "последнюю реплику собеседника кратко: 1–3 предложения, по-русски, по "
    "существу. Транскрипт может содержать ошибки распознавания: склеенные "
    "числа, пропущенные иностранные слова — учитывай это и не указывай на "
    "ошибки явно."
)

# Подсказка структурированного автоответа (PLAN.md «Этап 2. Автоответ»).
SYSTEM_STRUCT = (
    "Ты — помощник во время звонка. Проанализируй последнюю реплику "
    "собеседника с учётом контекста и верни JSON со полями: "
    '"needs_answer" (bool, нужен ли ответ), "question" (строка, вопрос '
    "собеседника с учётом контекста), \"needs_search\" (bool, нужен ли поиск "
    'фактов), "search_query" (строка, поисковый запрос или пустая строка). '
    "Транскрипт может содержать ошибки распознавания. Отвечай только JSON."
)

# Черновой формат одного вызова для замера 04b. Задача 04 может выбрать другой.
ONECALL_HEADER_PREFIX = "AUTO/1 "
ONECALL_SYSTEM = (
    "Ты — помощник во время звонка. За один ответ реши, нужна ли подсказка "
    "пользователю на последнюю реплику собеседника, и дай её. Сначала выдай "
    f'ровно одну строку, начинающуюся с "{ONECALL_HEADER_PREFIX}", затем JSON '
    'с полями "needs_answer" (boolean), "needs_search" (boolean) и '
    '"search_query" (string). needs_answer=true только когда собеседник задал '
    "вопрос, просит действие или явно ждёт содержательного ответа; на реплики-"
    'согласия, "ага", "понятно", приветствия и завершение разговора — false. '
    "needs_search=true только при необходимости внешних актуальных фактов. "
    "Если needs_answer=true, сразу после перевода строки дай краткий ответ "
    "пользователю на русском: 1–3 предложения по существу, без пояснений к "
    "заголовку. Если needs_answer=false, после заголовка ничего не пиши. "
    "Не используй markdown. Транскрипт может содержать ошибки распознавания: "
    "склеенные числа, пропущенные иностранные слова — учитывай это."
)
ONECALL_MAX_TOKENS = 1500
# В 20 запросах входят ровно пять реплик, на которые ответ не нужен (задача 04b).
NO_ANSWER_QUESTIONS = [
    "Ага.",
    "Понятно.",
    "Согласен, так и сделаем.",
    "Хорошо, спасибо.",
    "Да, всё верно.",
]

# Правдоподобные вопросы собеседника для замеров (30 штук).
QUESTIONS = [
    "Как у нас обстоят дела с миграцией базы данных на новый кластер?",
    "Когда планируешь закончить ревью моего пул-реквеста?",
    "Что решили по поводу нового тарифа для корпоративных клиентов?",
    "Можешь напомнить, какой у нас лимит на количество запросов в минуту?",
    "Как настроить автоматический бэкап на продовом сервере?",
    "Почему вчера упал сервис уведомлений, разобрались уже?",
    "Какие метрики мы смотрим перед релизом новой версии?",
    "Сколько времени занимает полный прогон интеграционных тестов?",
    "Куда мы в итоге переезжаем: в Kubernetes или остаёмся на виртуалках?",
    "Кто будет ответственным за документацию по новому API?",
    "Когда следующая встреча с заказчиком по интеграции?",
    "Какой статус у задачи про оптимизацию поиска по каталогу?",
    "Нужно ли нам обновлять зависимости перед новогодними праздниками?",
    "Как мы будем откатывать релиз, если что-то пойдёт не так?",
    "Есть ли у нас договорённость с подрядчиком о сроках сдачи работ?",
    "Что входит в минимальный объём работ для следующего спринта?",
    "Как быстро мы сможем добавить двухфакторную аутентификацию?",
    "Какие альтернативы рассматривали вместо текущего брокера сообщений?",
    "Почему выбрали именно эту библиотеку для работы с PDF?",
    "Когда планируется обновление дизайна личного кабинета?",
    "Кто из команды разбирается в настройке мониторинга лучше всех?",
    "Какой бюджет заложен на лицензии в следующем квартале?",
    "Нужно ли согласовывать с юристами новые условия оферты?",
    "Как мы храним секреты в пайплайне сборки сейчас?",
    "Что будем делать с устаревшими серверами после миграции?",
    "Как быстро техподдержка отвечает клиентам в среднем?",
    "Есть ли план по переводу мобильного приложения на новый фреймворк?",
    "Какие риски видишь в запуске партнёрской программы в январе?",
    "Можем ли мы масштабировать базу без остановки сервиса?",
    "Кто согласует тексты для рассылки перед отправкой?",
]

ONECALL_QUESTIONS = QUESTIONS[:15] + NO_ANSWER_QUESTIONS
ONECALL_REMINDER = (
    'Напоминание: первая строка ответа обязательно "AUTO/1 {...}" со всеми '
    "тремя полями. Даже на вопрос нельзя начинать сразу с ответа."
)


def build_context() -> list[dict[str, str]]:
    """Синтетический контекст диалога ~2–3 тыс. токенов.

    Чередуем реплики «Собеседник»/«Вы» рабочей тематики. Длина рассчитана
    так, чтобы вместе с подсказкой и вопросом получилось 2–3 тыс. токенов
    (грубая оценка: ~3,5 символа на токен для русского).
    """
    topics = [
        ("Собеседник", "Слушай, у нас на прошлой неделе опять падал сервис заказов. Дежурный сказал, что проблема была в пуле соединений с базой. Ты в курсе, что там поменяли? Меня заказчик уже спрашивает, когда это закончится, а я не могу ему внятно ответить, потому что деталей не знаю. Расскажи, что случилось и что сделали, чтобы не повторялось."),
        ("Вы", "Да, смотрел вчера внимательно. Увеличили максимальное число соединений с двадцати до пятидесяти и включили проверку соединения перед выдачей из пула. Плюс добавили метрику на время ожидания свободного соединения и алерт, если ожидание больше двух секунд дольше пяти минут. По графикам видно, что провалы совпадали с пиковой нагрузкой на отчёты, так что отдельно вынесли отчётные запросы в реплику для чтения."),
        ("Собеседник", "Пятидесяти может не хватить в пике. Помнишь, в конце ноября у нас была распродажа, и нагрузка выросла почти в три раза? Какой вообще запас по нагрузке мы закладываем? Мне важно понимать, выдержим ли мы новогодний трафик, или надо уже сейчас что-то докупать и перенастраивать, пока есть время спокойно всё проверить."),
        ("Вы", "По расчётам инфраструктуры запас двукратный от среднего пика прошлого месяца. Но я бы не стал полагаться только на пул: у нас ещё медленные запросы в отчётах, которые держат соединение по несколько секунд. Их оптимизация в бэклоге уже второй спринт. Предлагаю на этой неделе выделить день на разбор десяти самых тяжёлых запросов и прикинуть эффект от индексов. Если эффект подтвердится, внесём в спринт отдельной задачей с приоритетом выше среднего."),
        ("Собеседник", "Давай вернёмся к отчётам. Заказчик просил выгрузку за год, а она формируется минут десять. Это вообще приемлемо? Может, вынести в фоновую задачу? Он вчера в письме прямо написал, что если в следующем квартале отчёты будут формироваться дольше пяти минут, они пересмотрят условия договора по части сервиса. Это уже не технический, а коммерческий риск, и мне нужен план."),
        ("Вы", "Уже обсуждали с командой. План такой: тяжёлые отчёты уходят в очередь, пользователю приходит уведомление о готовности, файл лежит в хранилище сутки. Оценка — около четырёх дней разработки плюс тесты. Хочу взять это в следующий спринт. Параллельно прикинем, сколько стоит добавить кэширование типовых выгрузок: если заказчик запрашивает одни и те же срезы, мы можем отдавать готовый файл мгновенно. Это снимет большую часть претензий ещё до основной доработки."),
        ("Собеседник", "Согласен, это разумно. Ещё вопрос по мониторингу: алерты срабатывают слишком часто, все уже перестали на них реагировать. Падение диска предсказуемо за сутки, а мы узнаём, когда место кончилось. На прошлой неделе ночью упал бэкап именно из-за переполнения, и дежурный узнал об этом только утром из письма пользователя. Так дальше нельзя, нужна система, которая предупреждает заранее, а не констатирует факт."),
        ("Вы", "Тут две меры. Первая — пересмотреть пороги и убрать дублирующие проверки, их реально много, я насчитал почти сорок штук на один и тот же симптом. Вторая — добавить прогнозирующий алерт по скорости роста занятого места. Простая линейная экстраполяция на сутки вперёд уже сильно поможет. Заодно включим алерт на ошибки самого бэкапа: сейчас он падает тихо, и это отдельная проблема. Дежурный должен узнавать о неудачном бэкапе в течение пятнадцати минут, а не на следующее утро."),
        ("Собеседник", "Хорошо. И последнее на сегодня: документация по новому API до сих пор не обновлена, а партнёры уже задают вопросы в чате. Кто может заняться? Вчера партнёрская поддержка прислала список из двенадцати вопросов, и на половину из них я не могу ответить, потому что спецификация в вики устарела на две версии. Это бьёт по репутации, партнёры думают, что мы сами не понимаем, как работает наш продукт."),
        ("Вы", "Я возьму на себя, но не раньше четверга — до этого закрываю инцидент с очередями сообщений. Если горит, попроси аналитика собрать примеры запросов, я потом вычитаю и дополню. Заодно предлагаю договориться о правиле: любое изменение публичного API считается незавершённым, пока не обновлена документация и примеры. Иначе мы будем наступать на одни и те же грабли каждый релиз, а партнёры будут узнавать об изменениях из ошибок в своих интеграциях, что совсем неприемлемо."),
        ("Собеседник", "Договорились. Тогда завтра созвонимся в одиннадцать, сверим статусы по спринту и решим, что переносим. Учти, что в пятницу короткий день, половина команды уходит раньше. Ещё хочу обсудить кандидатуру нового тестировщика: резюме прислали вчера, опыт хороший, но он просит удалёнку на четыре дня в неделю, а у нас пока такой практики нет. Надо решить, готовы ли мы идти на такие условия ради сильного специалиста."),
        ("Вы", "Принято. Кстати, по пятницам у нас деплой заморожен, так что если релиз переносится, то только на понедельник. Это надо учесть в плане, чтобы не подвести заказчика. По кандидату предлагаю поступить так: зовём на техническое собеседование, а вопрос удалёнки обсуждаем отдельно после того, как поймём его уровень. Если он действительно сильный, четыре дня удалёнки — не та цена, из-за которой стоит отказываться, особенно с учётом того, сколько времени мы уже ищем человека на эту позицию."),
        ("Собеседник", "Логично. Тогда ещё один вопрос, пока не забыл: что с доступами для аудиторов? Они просят чтение логов за последние полгода, а у нас ротация настроена на тридцать дней. Получается, старые логи мы физически не сможем предоставить, и надо заранее объяснить это аудиторам, чтобы не выглядело так, будто мы что-то скрываем. Или есть архив, о котором я не знаю?"),
        ("Вы", "Архив есть, но неполный: сырые логи приложения складываются в хранилище с девяностодневным хранением, а вот системные журналы действительно ротируются через месяц. Предлагаю честно написать аудиторам, какие периоды мы можем покрыть, и приложить выдержку из политики хранения. Заодно поднимем вопрос об увеличении срока хранения хотя бы до ста восьмидесяти дней: это требование встречается всё чаще, и дешевле решить его заранее, чем каждый раз объясняться."),
    ]
    return [
        {"role": "user" if who == "Собеседник" else "assistant", "content": f"{who}: {text}"}
        for who, text in topics
    ]


@dataclass
class RunResult:
    """Результат одного запроса к шлюзу."""

    index: int
    question: str
    ttft: float | None = None        # время до первого токена контента, с
    first_event: float | None = None  # время до первого события потока (вкл. reasoning), с
    total: float | None = None       # полное время ответа, с
    tokens_out: int = 0              # число полученных токенов контента (кусков потока)
    reasoning_tokens_out: int = 0    # число кусков reasoning_content
    chars_out: int = 0
    tok_per_s: float | None = None       # видимые токены / (total - ttft)
    completion_tok_per_s: float | None = None  # все completion-токены / (total - ttft)
    ok: bool = False                 # запрос завершился без ошибок
    empty: bool = False              # ответ без контента (всё ушло в reasoning)
    json_ok: bool | None = None      # для struct-режима: ответ — корректный JSON с нужными полями
    error: str = ""
    response_format_supported: bool | None = None
    usage: dict = field(default_factory=dict)  # usage из последнего чанка (если шлюз присылает)
    text: str = ""                    # полный content; синтетические ответы для отчёта 04b
    header_done: float | None = None  # onecall: время до конца служебной строки, с
    answer_ttft: float | None = None  # onecall: время до первого символа краткого ответа, с
    header_ok: bool | None = None     # onecall: заголовок разобран по черновому формату
    header: dict | None = None        # onecall: значения needs_answer/needs_search/search_query
    expected_needs_answer: bool | None = None  # onecall: эталон для пяти реплик без ответа
    think_tag_in_content: bool = False  # задача 15: <think> в видимом content (искажает TTFT)


def generation_rates(run: RunResult) -> tuple[float | None, float | None]:
    """Скорость генерации по usage после первого видимого токена.

    Возвращает (видимые токены/с, все completion-токены/с). Видимые токены =
    completion_tokens - reasoning_tokens. TTFT исключается из знаменателя.
    Повторно применяется и к сохранённым JSON без обращения к сети.
    Очень малый интервал означает пакетную доставку SSE шлюзом: деление на
    него даёт фиктивные тысячи ток/с, такие значения в сводку не включаем.
    """
    if not run.usage or run.ttft is None or run.total is None:
        return None, None
    generation_time = run.total - run.ttft
    if generation_time < 0.1:
        return None, None
    completion = run.usage.get("completion_tokens")
    if not isinstance(completion, int) or completion < 0:
        return None, None
    details = run.usage.get("completion_tokens_details") or {}
    reasoning = details.get("reasoning_tokens", 0)
    if not isinstance(reasoning, int) or reasoning < 0:
        reasoning = 0
    visible = max(0, completion - reasoning)
    return visible / generation_time, completion / generation_time


def _err_text(exc: BaseException) -> str:
    """Короткое описание ошибки без тела ответа (в теле может быть эхо запроса)."""
    if isinstance(exc, httpx.HTTPStatusError):
        return f"HTTP {exc.response.status_code}"
    return f"{type(exc).__name__}: {exc}"[:200]


def parse_onecall_header(text: str) -> dict | None:
    """Разобрать первую строку чернового формата onecall (задача 04b).

    Тело ответа намеренно не проверяется: корректность именно заголовка нужна
    отдельно, чтобы не засчитать ответ с ошибочным needs_answer как успех.
    """
    line = text.split("\n", 1)[0].strip()
    if not line.startswith(ONECALL_HEADER_PREFIX):
        return None
    try:
        header = json.loads(line[len(ONECALL_HEADER_PREFIX):])
    except json.JSONDecodeError:
        return None
    if not isinstance(header, dict):
        return None
    if not isinstance(header.get("needs_answer"), bool):
        return None
    if not isinstance(header.get("needs_search"), bool):
        return None
    if not isinstance(header.get("search_query"), str):
        return None
    return header


def update_onecall_timing(res: RunResult, text: str, elapsed: float) -> None:
    """Обновить моменты конца заголовка и начала ответа по накопленному content."""
    newline = text.find("\n")
    if newline < 0:
        # needs_answer=false: валидный заголовок может быть всем ответом, без \n.
        if res.header_done is None and parse_onecall_header(text) is not None:
            res.header_done = elapsed
        return
    if res.header_done is None:
        res.header_done = elapsed
    if res.answer_ttft is None and text[newline + 1:].strip():
        res.answer_ttft = elapsed


async def stream_chat(
    client: httpx.AsyncClient,
    base: str,
    model: str,
    messages: list[dict[str, str]],
    max_tokens: int,
    index: int,
    question: str,
    use_json_mode: bool = False,
    onecall: bool = False,
    expected_needs_answer: bool | None = None,
    extra_body: dict | None = None,
) -> RunResult:
    """Один потоковый вызов chat/completions с замером TTFT и полного времени.

    extra_body (задача 15) — дополнительные поля запроса, например отключение
    рассуждений Qwen; обязательные поля они не заменяют.
    """
    res = RunResult(
        index=index, question=question, expected_needs_answer=expected_needs_answer
    )
    payload: dict = {
        "model": model,
        "messages": messages,
        "max_tokens": max_tokens,
        "temperature": 0.3,
        "stream": True,
        "stream_options": {"include_usage": True},
    }
    for key, value in (extra_body or {}).items():
        payload.setdefault(key, value)
    if use_json_mode:
        payload["response_format"] = {"type": "json_object"}
    started = time.perf_counter()
    chunks: list[str] = []
    reasoning_chunks = 0
    try:
        async with client.stream("POST", f"{base}/chat/completions", json=payload) as resp:
            resp.raise_for_status()
            async for line in resp.aiter_lines():
                if not line.startswith("data:"):
                    continue
                data = line[5:].strip()
                if data == "[DONE]":
                    break
                try:
                    obj = json.loads(data)
                except json.JSONDecodeError:
                    continue
                if res.first_event is None:
                    res.first_event = time.perf_counter() - started
                if isinstance(obj.get("usage"), dict):
                    res.usage = obj["usage"]
                choices = obj.get("choices") or []
                if not choices:
                    continue
                delta = choices[0].get("delta") or {}
                if delta.get("reasoning_content") or delta.get("reasoning"):
                    reasoning_chunks += 1
                piece = delta.get("content")
                if piece:
                    now = time.perf_counter() - started
                    if res.ttft is None:
                        res.ttft = now
                    chunks.append(piece)
                    if onecall:
                        update_onecall_timing(res, "".join(chunks), now)
        res.total = time.perf_counter() - started
        res.ok = True
        res.tokens_out = len(chunks)
        res.reasoning_tokens_out = reasoning_chunks
        text = "".join(chunks)
        res.text = text
        res.chars_out = len(text)
        res.empty = not text
        res.think_tag_in_content = "<think>" in text
        res.tok_per_s, res.completion_tok_per_s = generation_rates(res)
        if onecall:
            res.header = parse_onecall_header(text)
            res.header_ok = res.header is not None
        if use_json_mode:
            res.response_format_supported = True
            try:
                parsed = json.loads(text)
                need = {"needs_answer", "question", "needs_search", "search_query"}
                res.json_ok = isinstance(parsed, dict) and need.issubset(parsed.keys())
            except json.JSONDecodeError:
                res.json_ok = False
    except httpx.HTTPStatusError as exc:
        res.total = time.perf_counter() - started
        res.error = _err_text(exc)
        if use_json_mode and exc.response.status_code in (400, 404, 422):
            # Шлюз/модель не поддерживает response_format — признак для отчёта.
            res.response_format_supported = False
    except (httpx.HTTPError, asyncio.TimeoutError) as exc:
        res.total = time.perf_counter() - started
        res.error = _err_text(exc)
    return res


def summarize(results: list[RunResult]) -> dict:
    """Сводка по прогону: статистики TTFT/полного времени/скорости + доля ошибок."""
    ok = [r for r in results if r.ok]
    ttfts = [r.ttft for r in ok if r.ttft is not None]
    totals = [r.total for r in ok if r.total is not None]
    speeds = [r.tok_per_s for r in ok if r.tok_per_s is not None]
    completion_speeds = [
        r.completion_tok_per_s for r in ok if r.completion_tok_per_s is not None
    ]
    out: dict = {
        "requests": len(results),
        "ok": len(ok),
        "errors": len(results) - len(ok),
        "empty": sum(1 for r in ok if r.empty),
        "ttft_s": stats(ttfts),
        "first_event_s": stats([r.first_event for r in ok if r.first_event is not None]),
        "total_s": stats(totals),
        "tokens_per_s": stats(speeds),
        "completion_tokens_per_s": stats(completion_speeds),
        "reasoning_content_ratio": (
            sum(1 for r in ok if r.reasoning_tokens_out > 0) / len(ok) if ok else 0.0
        ),
    }
    headers = [r for r in ok if r.header_ok is not None]
    if headers:
        valid = [r for r in headers if r.header_ok]
        out["header_valid_ratio"] = len(valid) / len(headers)
        out["header_valid_count"] = f"{len(valid)}/{len(headers)}"
        out["header_done_s"] = stats([
            r.header_done for r in valid if r.header_done is not None
        ])
        out["answer_ttft_s"] = stats([
            r.answer_ttft for r in valid if r.answer_ttft is not None
        ])
        negatives = [r for r in ok if r.expected_needs_answer is False]
        if negatives:
            correct = sum(
                1 for r in negatives
                if r.header is not None and r.header["needs_answer"] is False
            )
            out["no_answer_correct_ratio"] = correct / len(negatives)
            out["no_answer_correct_count"] = f"{correct}/{len(negatives)}"
    usages = [r.usage for r in ok if r.usage]
    if usages:
        prompt = [u.get("prompt_tokens", 0) for u in usages]
        completion = [u.get("completion_tokens", 0) for u in usages]
        reasoning = [
            (u.get("completion_tokens_details") or {}).get("reasoning_tokens", 0)
            for u in usages
        ]
        out["usage_mean"] = {
            "prompt_tokens": round(sum(prompt) / len(prompt)),
            "completion_tokens": round(sum(completion) / len(completion)),
            "reasoning_tokens": round(sum(reasoning) / len(reasoning)),
        }
    json_vals = [r.json_ok for r in ok if r.json_ok is not None]
    if json_vals:
        out["json_valid_ratio"] = sum(1 for v in json_vals if v) / len(json_vals)
        out["json_valid_count"] = f"{sum(1 for v in json_vals if v)}/{len(json_vals)}"
    rf = [r.response_format_supported for r in results if r.response_format_supported is not None]
    if rf:
        out["response_format_supported"] = any(rf)
    return out


async def run_models(client: httpx.AsyncClient, base: str) -> dict:
    """GET /v1/models: список моделей и признак наличия kimi-k3."""
    resp = await client.get(f"{base}/models")
    resp.raise_for_status()
    data = resp.json()
    ids = sorted(m.get("id", "") for m in data.get("data", []) if isinstance(m, dict))
    kimi = [m for m in ids if "kimi" in m.lower()]
    return {"all_models": ids, "kimi_models": kimi, "has_kimi_k3": "kimi-k3" in ids}


async def run_batch(
    client: httpx.AsyncClient,
    base: str,
    model: str,
    mode: str,
    count: int,
    concurrency: int,
    onecall_reminder: bool = False,
) -> list[RunResult]:
    """Прогон count запросов с ограничением параллелизма (по умолчанию 1 — честная задержка)."""
    context = build_context()
    sem = asyncio.Semaphore(concurrency)

    async def one(i: int) -> RunResult:
        questions = ONECALL_QUESTIONS if mode == "onecall" else QUESTIONS
        question = questions[i % len(questions)]
        if mode == "struct":
            messages = [{"role": "system", "content": SYSTEM_STRUCT}, *context,
                        {"role": "user", "content": f"Собеседник: {question}"}]
            # Запас на reasoning: у kimi-k3 часть токенов уходит в рассуждение.
            max_tokens = 1200
        elif mode == "onecall":
            last = f"Собеседник: {question}"
            if onecall_reminder:
                last += "\n" + ONECALL_REMINDER
            messages = [{"role": "system", "content": ONECALL_SYSTEM}, *context,
                        {"role": "user", "content": last}]
            max_tokens = ONECALL_MAX_TOKENS
        else:
            messages = [{"role": "system", "content": SYSTEM_SHORT}, *context,
                        {"role": "user", "content": f"Собеседник: {question}"}]
            max_tokens = 1500
        async with sem:
            return await stream_chat(
                client, base, model, messages, max_tokens, i, question,
                use_json_mode=(mode == "struct"), onecall=(mode == "onecall"),
                expected_needs_answer=(
                    question not in NO_ANSWER_QUESTIONS if mode == "onecall" else None
                ),
            )

    return await asyncio.gather(*(one(i) for i in range(count)))


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    p = argparse.ArgumentParser(
        description=__doc__,
        formatter_class=argparse.RawDescriptionHelpFormatter,
    )
    p.add_argument("--mode", choices=["models", "short", "struct", "compare", "onecall"],
                   default="short", help="режим замера (по умолчанию short)")
    p.add_argument("--base", default=os.environ.get("AI_API_BASE", DEFAULT_BASE),
                   help="базовый URL шлюза (по умолчанию из AI_API_BASE)")
    p.add_argument("--model", default=os.environ.get("AI_MODEL", DEFAULT_MODEL),
                   help="модель для short/struct/onecall (по умолчанию из AI_MODEL)")
    p.add_argument("--models", default=",".join(DEFAULT_COMPARE),
                   help="модели для compare, через запятую")
    p.add_argument("--count", type=int, default=30,
                   help="число запросов в режиме (по умолчанию 30; для compare — на модель)")
    p.add_argument("--concurrency", type=int, default=1,
                   help="параллельных запросов (по умолчанию 1)")
    p.add_argument("--onecall-reminder", action="store_true",
                   help="onecall: повторить формат после последней реплики (вариант 04b)")
    p.add_argument("--timeout", type=float, default=120.0, help="тайм-аут запроса, с")
    p.add_argument("--out", help="куда записать сырой JSON результата")
    return p.parse_args(argv)


async def amain(argv: list[str] | None = None) -> int:
    args = parse_args(argv)
    key = os.environ.get("AI_API_KEY", "").strip()
    if not key:
        print(
            "ОШИБКА: переменная окружения AI_API_KEY не задана.\n"
            "Добавьте ключ в .env в корне проекта (не коммитится) и запустите "
            "скрипт через compose.dev.yml — файл .env подхватывается автоматически.",
            file=sys.stderr,
        )
        return 2

    base = args.base.rstrip("/")
    headers = {"Authorization": f"Bearer {key}"}
    timeout = httpx.Timeout(args.timeout, connect=30.0)
    result: dict = {
        "script": "llm_latency.py",
        "mode": args.mode,
        "base": base,
        "onecall_reminder": args.onecall_reminder,
        "started_at": time.strftime("%Y-%m-%dT%H:%M:%S%z"),
    }

    async with httpx.AsyncClient(headers=headers, timeout=timeout) as client:
        # Список моделей нужен во всех режимах (идёт в отчёт).
        try:
            result["models"] = await run_models(client, base)
        except httpx.HTTPError as exc:
            print(f"ОШИБКА: GET /v1/models не удался: {_err_text(exc)}", file=sys.stderr)
            return 1
        print(f"Модели шлюза: {', '.join(result['models']['all_models'])}")
        print(f"kimi-k3 доступна: {result['models']['has_kimi_k3']}")

        if args.mode == "models":
            pass
        elif args.mode in ("short", "struct", "onecall"):
            print(f"Прогон {args.count} запросов ({args.mode}), модель {args.model} ...")
            runs = await run_batch(
                client, base, args.model, args.mode, args.count, args.concurrency,
                onecall_reminder=args.onecall_reminder,
            )
            result["model"] = args.model
            result["summary"] = summarize(runs)
            result["runs"] = [r.__dict__ for r in runs]
            s = result["summary"]
            print(
                f"ok={s['ok']}/{s['requests']} (пустых: {s['empty']})  "
                f"TTFT p50={s['ttft_s']['p50']:.3f} с "
                f"p95={s['ttft_s']['p95']:.3f} с  total p50={s['total_s']['p50']:.3f} с "
                f"p95={s['total_s']['p95']:.3f} с"
            )
            if "usage_mean" in s:
                print(f"Средний usage: {s['usage_mean']}")
            if "json_valid_ratio" in s:
                print(f"Корректный JSON: {s['json_valid_count']} "
                      f"({s['json_valid_ratio'] * 100:.0f} %), "
                      f"response_format поддержан: {s.get('response_format_supported')}")
            if "header_valid_ratio" in s:
                print(f"Корректный заголовок: {s['header_valid_count']} "
                      f"({s['header_valid_ratio'] * 100:.0f} %); "
                      f"без ответа верно: {s.get('no_answer_correct_count', '—')}")
        else:  # compare
            result["compare"] = {}
            for model in [m.strip() for m in args.models.split(",") if m.strip()]:
                print(f"Прогон {args.count} запросов (short), модель {model} ...")
                runs = await run_batch(client, base, model, "short", args.count, args.concurrency)
                result["compare"][model] = {
                    "summary": summarize(runs),
                    "runs": [r.__dict__ for r in runs],
                }
                s = result["compare"][model]["summary"]
                print(
                    f"  {model}: ok={s['ok']}/{s['requests']}  "
                    f"TTFT p50={s['ttft_s']['p50']:.3f} с p95={s['ttft_s']['p95']:.3f} с  "
                    f"total p50={s['total_s']['p50']:.3f} с p95={s['total_s']['p95']:.3f} с"
                )

    result["finished_at"] = time.strftime("%Y-%m-%dT%H:%M:%S%z")
    if args.out:
        out_path = Path(args.out)
        out_path.parent.mkdir(parents=True, exist_ok=True)
        out_path.write_text(json.dumps(result, ensure_ascii=False, indent=2))
        print(f"Сырые данные записаны: {out_path}")
    return 0


def main() -> int:
    try:
        return asyncio.run(amain())
    except KeyboardInterrupt:
        return 130


if __name__ == "__main__":
    raise SystemExit(main())
