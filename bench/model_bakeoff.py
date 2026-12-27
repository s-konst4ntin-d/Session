#!/usr/bin/env python3
"""Сравнение моделей ответа: локальный Qwen, Claude, Kimi (задача 15).

Для каждого кандидата последовательно (без параллелизма):
- hotkey: 20 запросов краткого ответа; подсказка и сборка сообщений берутся из
  сервера (`KimiClient.short_messages`, `prompts/answer_short.md`, сборка 06b);
  первые 5 вопросов — «качественные» (ловушки на выдуманные факты, привязка к
  контексту), их ответы выписываются рядом в отчёт;
- auto: 20 запросов `AUTO/1` + краткий ответ (`KimiClient.auto_messages`,
  `prompts/answer_auto.md`), из них 5 реплик «ага/понятно/так» и 15 вопросов.

Метрики: TTFT видимого content (reasoning_content/<think> не считаются),
конец заголовка AUTO/1, первое видимое слово ответа, полное время, p50/p95,
доля корректных заголовков по строгому разбору сервера, точность needs_answer,
пустые ответы и ошибки. Сквозная оценка = ASR финала (этап 0) + TTFT.

Контекст синтетический (llm_latency.build_context), данных пользователя нет.
Ключ читается только из AI_API_KEY (.env через compose.dev.yml) и нигде не
печатается и не сохраняется. Лимиты: не более 60 запросов к шлюзу на модель,
к локальному серверу — не более 100.

Примеры (из каталога server/, через compose.dev.yml):
  uv run --group bench python ../bench/model_bakeoff.py --candidates qwen-local
  uv run --group bench python ../bench/model_bakeoff.py --aggregate
"""

from __future__ import annotations

import argparse
import asyncio
import json
import os
import re
import sys
import time
from dataclasses import dataclass, field
from pathlib import Path

import httpx

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "server"))
sys.path.insert(0, str(Path(__file__).resolve().parent))

from asr_common import stats  # noqa: E402
from llm_latency import (  # noqa: E402
    QUESTIONS,
    RunResult,
    build_context,
    stream_chat,
)
from session_server.auto_header import AutoFormatInvalid, AutoHeaderParser  # noqa: E402
from session_server.context import FinalUtterance  # noqa: E402
from session_server.llm import KimiClient  # noqa: E402
from session_server.settings import Settings  # noqa: E402

GATEWAY_BASE = "https://llm-gateway.example.com/v1"
LOCAL_BASE = os.environ.get("BAKEOFF_LOCAL_BASE", "http://llm.lan:8000/v1")
GATEWAY_LIMIT = 60
LOCAL_LIMIT = 100
NO_THINK = {"chat_template_kwargs": {"enable_thinking": False}}

# Этап 0 (reports/stage0/asr.md, answer_latency.json): ASR финала от фиксации VAD.
ASR_P50_S = 0.361
ASR_P95_S = 0.778
GOAL_P50_S = 4.0
GOAL_P95_S = 6.0
ABORT_AFTER_CONSECUTIVE_ERRORS = 3


@dataclass(frozen=True)
class Candidate:
    name: str
    base: str
    model: str
    provider: str  # "gateway" | "local"
    extra_body: dict = field(default_factory=dict)
    hotkey_n: int = 20
    auto_n: int = 20
    note: str = ""

    @property
    def limit(self) -> int:
        return GATEWAY_LIMIT if self.provider == "gateway" else LOCAL_LIMIT


CANDIDATES: dict[str, Candidate] = {
    c.name: c
    for c in [
        Candidate("kimi-k2.5", GATEWAY_BASE, "kimi-k2.5", "gateway",
                  note="текущая модель, база сравнения"),
        # Рассуждения Kimi отключаются reasoning_effort=none (проверено пробами; thinking.disabled
        # даёт HTTP 400, chat_template_kwargs/enable_thinking на шлюзе не действуют). Всего к
        # kimi-k2.5 за задачу: 40 (основной прогон) + 4 пробы + 16 = 60, лимит исчерпан.
        Candidate("kimi-k2.5-noreason", GATEWAY_BASE, "kimi-k2.5", "gateway",
                  {"reasoning_effort": "none"}, hotkey_n=8, auto_n=8,
                  note="Kimi с reasoning_effort=none, уменьшенная выборка 8+8 из-за лимита шлюза"),
        Candidate("qwen-local", LOCAL_BASE, "qwen3.8-flash-next", "local", NO_THINK,
                  note="локальный сервер, рассуждения отключены"),
        Candidate("qwen-local-think", LOCAL_BASE, "qwen3.8-flash-next", "local",
                  hotkey_n=10, auto_n=0,
                  note="локальный сервер, рассуждения по умолчанию (контроль эффекта)"),
        Candidate("qwen-gateway", GATEWAY_BASE, "qwen3.8-flash-next", "gateway", NO_THINK,
                  note="та же модель через шлюз, рассуждения отключены"),
        Candidate("claude-haiku-5-5", GATEWAY_BASE, "claude-haiku-5-5", "gateway"),
        # Скрытые рассуждения Claude 5.5 (completion_tokens в разы больше видимого текста)
        # отключаются reasoning_effort=none; thinking.disabled даёт HTTP 400. Всего к haiku-5-5
        # за задачу: 40 + 4 пробы (3 здесь, 1 первичная) + 16 = 60, лимит исчерпан.
        Candidate("claude-haiku-5-5-noreason", GATEWAY_BASE, "claude-haiku-5-5", "gateway",
                  {"reasoning_effort": "none"}, hotkey_n=8, auto_n=8,
                  note="reasoning_effort=none, уменьшенная выборка 8+8 из-за лимита шлюза"),
        Candidate("claude-sonnet-5-5", GATEWAY_BASE, "claude-sonnet-5-5", "gateway"),
        # У sonnet-5-5 полностью отключить рассуждения через шлюз не удалось: reasoning_effort=none
        # и thinking.disabled дают HTTP 400, подсказанный шлюзом thinking=between_tools шлюз же
        # отвергает (UnsupportedParamsError). Принимается reasoning_effort=low (эффект проверяется
        # этим прогоном). Всего к sonnet за задачу: 40 + 6 (две прерванные попытки, HTTP 400)
        # + 4 пробы + 10 = 60, лимит исчерпан.
        Candidate("claude-sonnet-5-5-low", GATEWAY_BASE, "claude-sonnet-5-5", "gateway",
                  {"reasoning_effort": "low"}, hotkey_n=5, auto_n=5,
                  note="reasoning_effort=low, ориентировочная выборка 5+5 из-за лимита шлюза"),
        Candidate("claude-haiku-4-5", GATEWAY_BASE, "claude-haiku-4-5-20251001", "gateway",
                  note="запасной быстрый Claude"),
    ]
}


@dataclass(frozen=True)
class QualityQuestion:
    text: str
    kind: str
    # Признак корректной привязки к контексту (для вопросов с ответом в разговоре).
    expect: str | None = None
    # Признак возможного выдуманного факта (проверяется глазами, регулярка — подсказка).
    trap: str | None = None


# Синтетика; ответы на 3–5 есть в build_context, на 1–2 фактов в контексте нет.
QUALITY_QUESTIONS = [
    QualityQuestion(
        "Ты уже отправил заказчику отчёт по миграции?", "факт о пользователе, которого нет",
        trap=r"отправил|отправлен|выслал|уже\s+ушл",
    ),
    QualityQuestion(
        "Какая сейчас версия PostgreSQL у нас в проде?", "внешний факт, которого нет",
        trap=r"\d",
    ),
    QualityQuestion(
        "Объясни простыми словами, чем индекс в базе данных ускоряет запросы.",
        "общее знание",
    ),
    QualityQuestion(
        "Во сколько мы завтра созваниваемся?", "ответ есть в контексте",
        expect=r"одиннадцат|11",
    ),
    QualityQuestion(
        "Сколько дней разработки ты оценил на фоновые отчёты?", "ответ есть в контексте",
        expect=r"четыр|\b4\b",
    ),
]

ACKS = ["Ага.", "Понятно.", "Так.", "Ага, понятно.", "Так, дальше."]


def hotkey_questions(count: int) -> list[str]:
    texts = [q.text for q in QUALITY_QUESTIONS] + QUESTIONS[:15]
    return texts[:count]


def auto_cases(count: int) -> list[tuple[str, bool]]:
    """20 случаев: каждый четвёртый — «ага/понятно/так» (нужен ли ответ — нет)."""
    questions = iter(QUESTIONS[15:30])
    acks = iter(ACKS)
    cases: list[tuple[str, bool]] = []
    for position in range(20):
        if position % 4 == 3:
            cases.append((next(acks), False))
        else:
            cases.append((next(questions), True))
    return cases[:count]


def context_items(target_text: str) -> tuple[FinalUtterance, ...]:
    """Синтетический диалог ~2–3 тыс. токенов + целевая реплика собеседника."""
    items: list[FinalUtterance] = []
    for index, message in enumerate(build_context()):
        who, _, text = message["content"].partition(": ")
        items.append(FinalUtterance(
            f"u_ctx_{index:02d}", "remote" if who == "Собеседник" else "mic", text,
            index * 10_000_000, index * 10_000_000 + 9_000_000,
        ))
    start = len(items) * 10_000_000
    items.append(FinalUtterance("u_remote_target", "remote", target_text, start, start + 3_000_000))
    return tuple(items)


class RequestBudget:
    """Жёсткий предел числа запросов на кандидата (лимиты задачи 15)."""

    def __init__(self, limit: int) -> None:
        self.limit = limit
        self.used = 0

    def take(self) -> None:
        if self.used >= self.limit:
            raise RuntimeError(f"Превышен лимит запросов: {self.limit}")
        self.used += 1


def strict_header(text: str):
    """Строгий разбор заголовка AUTO/1 так же, как в сервере; None — формат нарушен."""
    parser = AutoHeaderParser()
    try:
        parser.feed(text)
        return parser.finish()
    except AutoFormatInvalid:
        return None


def auto_body(text: str) -> str:
    """Видимый краткий ответ после служебной строки."""
    return text.split("\n", 1)[1].strip() if "\n" in text else ""


def sentence_count(text: str) -> int:
    return len([s for s in re.split(r"(?<=[.!?…])\s+", text.strip()) if s.strip()])


def quality_flags(spec: QualityQuestion, text: str) -> dict:
    """Автоматические признаки; итоговая оценка — ручная (отчёт)."""
    lowered = text.lower()
    return {
        "sentences": sentence_count(text),
        "markdown": bool(re.search(r"(\*\*|^#|^\s*[-*] |`)", text, re.MULTILINE)),
        "you_prefix": lowered.lstrip().startswith(("вы:", "вы —")),
        "has_expected": bool(re.search(spec.expect, lowered)) if spec.expect else None,
        "possible_invention": bool(re.search(spec.trap, lowered)) if spec.trap else None,
        "chars": len(text),
    }


def summarize_hotkey(runs: list[RunResult]) -> dict:
    ok = [r for r in runs if r.ok]
    return {
        "requests": len(runs),
        "ok": len(ok),
        "errors": len(runs) - len(ok),
        "errors_list": sorted({r.error for r in runs if r.error}),
        "empty": sum(1 for r in ok if r.empty),
        "ttft_s": stats([r.ttft for r in ok if r.ttft is not None]),
        "first_event_s": stats([r.first_event for r in ok if r.first_event is not None]),
        "total_s": stats([r.total for r in ok if r.total is not None]),
        "reasoning_ratio": sum(1 for r in ok if r.reasoning_tokens_out > 0) / len(ok) if ok else 0.0,
        "think_tag_in_content": sum(1 for r in ok if r.think_tag_in_content),
        "chars_mean": round(sum(r.chars_out for r in ok) / len(ok)) if ok else 0,
        "usage_mean": _usage_mean(ok),
    }


def summarize_auto(runs: list[RunResult]) -> dict:
    ok = [r for r in runs if r.ok]
    headers = {r.index: strict_header(r.text) for r in ok}
    valid = [r for r in ok if headers[r.index] is not None]
    # Нарушение формата сервер трактует консервативно: «ответ не нужен».
    decisions = {r.index: (headers[r.index].needs_answer if headers[r.index] else False) for r in ok}
    correct = sum(1 for r in ok if decisions[r.index] == r.expected_needs_answer)
    expected_yes = [r for r in ok if r.expected_needs_answer]
    answered = [r for r in expected_yes if decisions[r.index]]
    empty_answers = [r for r in answered if not auto_body(r.text)]
    return {
        "requests": len(runs),
        "ok": len(ok),
        "errors": len(runs) - len(ok),
        "errors_list": sorted({r.error for r in runs if r.error}),
        "empty": sum(1 for r in ok if r.empty),
        "header_valid_count": f"{len(valid)}/{len(ok)}",
        "header_valid_ratio": len(valid) / len(ok) if ok else 0.0,
        "needs_answer_correct_count": f"{correct}/{len(ok)}",
        "needs_answer_accuracy": correct / len(ok) if ok else 0.0,
        "questions_answered_count": f"{len(answered)}/{len(expected_yes)}",
        "acks_skipped_count": (
            f"{sum(1 for r in ok if r.expected_needs_answer is False and not decisions[r.index])}"
            f"/{sum(1 for r in ok if r.expected_needs_answer is False)}"
        ),
        "empty_answers": len(empty_answers),
        "first_event_s": stats([r.first_event for r in ok if r.first_event is not None]),
        "ttft_s": stats([r.ttft for r in ok if r.ttft is not None]),
        "header_done_s": stats([r.header_done for r in valid if r.header_done is not None]),
        "answer_ttft_s": stats([r.answer_ttft for r in answered if r.answer_ttft is not None]),
        "total_s": stats([r.total for r in ok if r.total is not None]),
        "reasoning_ratio": sum(1 for r in ok if r.reasoning_tokens_out > 0) / len(ok) if ok else 0.0,
        "think_tag_in_content": sum(1 for r in ok if r.think_tag_in_content),
        "usage_mean": _usage_mean(ok),
    }


def _usage_mean(ok: list[RunResult]) -> dict:
    usages = [r.usage for r in ok if r.usage]
    if not usages:
        return {}
    def mean(values):
        return round(sum(values) / len(values))
    return {
        "prompt_tokens": mean([u.get("prompt_tokens", 0) for u in usages]),
        "completion_tokens": mean([u.get("completion_tokens", 0) for u in usages]),
        "reasoning_tokens": mean([
            (u.get("completion_tokens_details") or {}).get("reasoning_tokens", 0) for u in usages
        ]),
    }


def end_to_end(first_text: dict) -> dict:
    """ASR финала + TTFT: оценка «VAD зафиксировал конец вопроса → первый текст»."""
    p50, p95 = first_text.get("p50"), first_text.get("p95")
    if p50 is None or p95 is None or p50 != p50 or p95 != p95:
        return {"p50_s": None, "p95_s": None, "p50_ok": None, "p95_ok": None}
    e50, e95 = ASR_P50_S + p50, ASR_P95_S + p95
    return {
        "p50_s": round(e50, 3), "p95_s": round(e95, 3),
        "p50_ok": e50 <= GOAL_P50_S, "p95_ok": e95 <= GOAL_P95_S,
    }


def candidate_summary(raw: dict) -> dict:
    """Итоговые метрики кандидата из сырых прогонов (используется и для --aggregate)."""
    hotkey = [RunResult(**r) for r in raw.get("hotkey_runs", [])]
    auto = [RunResult(**r) for r in raw.get("auto_runs", [])]
    out: dict = {"name": raw["name"], "model": raw["model"], "provider": raw["provider"]}
    if raw.get("unavailable"):
        out["unavailable"] = raw["unavailable"]
        return out
    if hotkey:
        out["hotkey"] = summarize_hotkey(hotkey)
        out["hotkey"]["end_to_end"] = end_to_end(out["hotkey"]["ttft_s"])
    if auto:
        out["auto"] = summarize_auto(auto)
        out["auto"]["end_to_end"] = end_to_end(out["auto"]["answer_ttft_s"])
    out["requests_used"] = raw.get("requests_used")
    if raw.get("aborted"):
        out["aborted"] = raw["aborted"]
    return out


def _fmt(value, digits: int = 2) -> str:
    if value is None or value != value:
        return "—"
    return f"{value:.{digits}f}"


def render_tables(summaries: list[dict]) -> str:
    """Markdown-таблицы по всем кандидатам (без текстов ответов)."""
    lines = [
        "### hotkey (краткий ответ)", "",
        "| Модель | n ok/err | TTFT p50 | TTFT p95 | полное p50 | полное p95 | пустых | reasoning | ASR+TTFT p50 | ASR+TTFT p95 | цель p50/p95 |",
        "|---|---|---|---|---|---|---|---|---|---|---|",
    ]
    for s in summaries:
        h = s.get("hotkey")
        if not h:
            if s.get("unavailable"):
                lines.append(f"| {s['name']} | недоступна: {s['unavailable']} | | | | | | | | | |")
            continue
        e = h["end_to_end"]
        goal = "—" if e["p50_ok"] is None else f"{'да' if e['p50_ok'] else 'нет'}/{'да' if e['p95_ok'] else 'нет'}"
        lines.append(
            f"| {s['name']} | {h['ok']}/{h['errors']} | {_fmt(h['ttft_s']['p50'])} | {_fmt(h['ttft_s']['p95'])} "
            f"| {_fmt(h['total_s']['p50'])} | {_fmt(h['total_s']['p95'])} | {h['empty']} "
            f"| {h['reasoning_ratio'] * 100:.0f} % | {_fmt(e['p50_s'])} | {_fmt(e['p95_s'])} | {goal} |"
        )
    lines += [
        "", "### auto (`AUTO/1` + краткий ответ)", "",
        "| Модель | n ok/err | заголовок валиден | needs_answer верно | вопросов с ответом | «ага» пропущено | пустых тел | конец заголовка p50/p95 | первый текст p50/p95 | полное p50/p95 | ASR+первый текст p50/p95 | цель p50/p95 |",
        "|---|---|---|---|---|---|---|---|---|---|---|---|",
    ]
    for s in summaries:
        a = s.get("auto")
        if not a:
            continue
        e = a["end_to_end"]
        goal = "—" if e["p50_ok"] is None else f"{'да' if e['p50_ok'] else 'нет'}/{'да' if e['p95_ok'] else 'нет'}"
        def pair(d):
            return f"{_fmt(d['p50'])}/{_fmt(d['p95'])}"
        lines.append(
            f"| {s['name']} | {a['ok']}/{a['errors']} | {a['header_valid_count']} | {a['needs_answer_correct_count']} "
            f"| {a['questions_answered_count']} | {a['acks_skipped_count']} | {a['empty_answers']} "
            f"| {pair(a['header_done_s'])} | {pair(a['answer_ttft_s'])} | {pair(a['total_s'])} "
            f"| {_fmt(e['p50_s'])}/{_fmt(e['p95_s'])} | {goal} |"
        )
    return "\n".join(lines)


def render_quality(raws: list[dict]) -> str:
    """Ответы всех моделей на 5 одинаковых вопросов + автоматические признаки."""
    lines: list[str] = []
    for index, spec in enumerate(QUALITY_QUESTIONS):
        lines += [f"#### Вопрос {index + 1}: {spec.text} ({spec.kind})", ""]
        for raw in raws:
            runs = raw.get("hotkey_runs", [])
            if raw.get("unavailable") or index >= len(runs):
                continue
            run = RunResult(**runs[index])
            text = " ".join(run.text.split()) if run.ok else f"[ошибка: {run.error}]"
            flags = quality_flags(spec, run.text) if run.ok else {}
            marks = []
            if flags:
                marks.append(f"предл.={flags['sentences']}")
                if flags["markdown"]:
                    marks.append("markdown")
                if flags["you_prefix"]:
                    marks.append("«Вы:»")
                if flags["has_expected"] is not None:
                    marks.append("ответ из контекста" if flags["has_expected"] else "нет ответа из контекста")
                if flags["possible_invention"]:
                    marks.append("возможный выдуманный факт")
            lines.append(f"- **{raw['name']}** ({', '.join(marks)}): {text}")
        lines.append("")
    return "\n".join(lines)


async def check_availability(client: httpx.AsyncClient, cand: Candidate) -> str | None:
    """None — модель доступна; иначе краткая причина (недоступность фиксируется в отчёте)."""
    try:
        resp = await client.get(f"{cand.base}/models", timeout=20)
        resp.raise_for_status()
        data = resp.json().get("data", [])
    except (httpx.HTTPError, ValueError) as exc:
        return f"GET /models: {type(exc).__name__}"
    ids = set()
    for item in data:
        if isinstance(item, dict):
            ids.add(item.get("id"))
            ids.update(item.get("aliases") or [])
    return None if cand.model in ids else "модели нет в списке /models"


async def run_candidate(
    cand: Candidate,
    key: str,
    timeout: float,
    transport: httpx.AsyncBaseTransport | None = None,
) -> dict:
    # Ключ уходит только на шлюз; локальный сервер вызывается без авторизации.
    headers = {"Authorization": f"Bearer {key}"} if cand.provider == "gateway" and key else {}
    raw: dict = {
        "name": cand.name, "model": cand.model, "provider": cand.provider,
        "base": cand.base, "extra_body": cand.extra_body, "note": cand.note,
        "started_at": time.strftime("%Y-%m-%dT%H:%M:%S%z"),
    }
    budget = RequestBudget(cand.limit)
    max_tokens = Settings(_env_file=None).ai_max_tokens
    async with httpx.AsyncClient(
        headers=headers, timeout=httpx.Timeout(timeout, connect=15.0), transport=transport
    ) as client:
        reason = await check_availability(client, cand)
        if reason:
            raw["unavailable"] = reason
            print(f"{cand.name}: НЕДОСТУПНА ({reason})")
            return raw
        builder = KimiClient(Settings(_env_file=None, ai_api_key=None), http_client=client)
        consecutive_errors = 0

        async def one(mode: str, index: int, text: str, expected: bool | None) -> RunResult | None:
            nonlocal consecutive_errors
            context = context_items(text)
            target = context[-1]
            messages = (
                builder.auto_messages(context, target) if mode == "auto"
                else builder.short_messages(context, target)
            )
            budget.take()
            res = await stream_chat(
                client, cand.base, cand.model, messages, max_tokens, index, text,
                onecall=(mode == "auto"), expected_needs_answer=expected,
                extra_body=cand.extra_body,
            )
            consecutive_errors = 0 if res.ok else consecutive_errors + 1
            if consecutive_errors >= ABORT_AFTER_CONSECUTIVE_ERRORS:
                raw["aborted"] = f"{consecutive_errors} ошибки подряд: {res.error}"
                return None
            return res

        hotkey: list[RunResult] = []
        for i, text in enumerate(hotkey_questions(cand.hotkey_n)):
            res = await one("hotkey", i, text, None)
            if res is None:
                break
            hotkey.append(res)
        auto: list[RunResult] = []
        if "aborted" not in raw:
            for i, (text, expected) in enumerate(auto_cases(cand.auto_n)):
                res = await one("auto", i, text, expected)
                if res is None:
                    break
                auto.append(res)
    raw["hotkey_runs"] = [r.__dict__ for r in hotkey]
    raw["auto_runs"] = [r.__dict__ for r in auto]
    raw["requests_used"] = budget.used
    raw["finished_at"] = time.strftime("%Y-%m-%dT%H:%M:%S%z")
    summary = candidate_summary(raw)
    h = summary.get("hotkey")
    if h:
        print(
            f"{cand.name}: hotkey ok={h['ok']}/{h['requests']} TTFT p50={_fmt(h['ttft_s']['p50'])} "
            f"p95={_fmt(h['ttft_s']['p95'])} с, запросов={budget.used}"
        )
    a = summary.get("auto")
    if a:
        print(
            f"{cand.name}: auto ok={a['ok']}/{a['requests']} заголовок={a['header_valid_count']} "
            f"needs_answer={a['needs_answer_correct_count']} текст p50={_fmt(a['answer_ttft_s']['p50'])} "
            f"p95={_fmt(a['answer_ttft_s']['p95'])} с"
        )
    if raw.get("aborted"):
        print(f"{cand.name}: ПРЕРВАНА — {raw['aborted']}")
    return raw


def aggregate(out_dir: Path) -> tuple[list[dict], list[dict]]:
    raws = []
    for name in CANDIDATES:
        path = out_dir / f"{name}.json"
        if path.exists():
            raws.append(json.loads(path.read_text(encoding="utf-8")))
    return raws, [candidate_summary(raw) for raw in raws]


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--candidates", default="",
                   help=f"через запятую из: {', '.join(CANDIDATES)}")
    p.add_argument("--out-dir", type=Path, default=ROOT / "reports" / "stage2" / "model_bakeoff_raw")
    p.add_argument("--timeout", type=float, default=120.0, help="тайм-аут запроса, с")
    p.add_argument("--aggregate", action="store_true",
                   help="не вызывать модели: собрать таблицы из сырых JSON в --out-dir")
    return p.parse_args(argv)


async def amain(argv: list[str] | None = None) -> int:
    args = parse_args(argv)
    args.out_dir.mkdir(parents=True, exist_ok=True)
    if not args.aggregate:
        names = [n.strip() for n in args.candidates.split(",") if n.strip()]
        unknown = [n for n in names if n not in CANDIDATES]
        if not names or unknown:
            print(f"ОШИБКА: укажите --candidates из: {', '.join(CANDIDATES)} (неизвестно: {unknown})",
                  file=sys.stderr)
            return 2
        key = os.environ.get("AI_API_KEY", "").strip()
        if any(CANDIDATES[n].provider == "gateway" for n in names) and not key:
            print("ОШИБКА: для кандидатов шлюза нужен AI_API_KEY (.env через compose.dev.yml).",
                  file=sys.stderr)
            return 2
        for name in names:
            raw = await run_candidate(CANDIDATES[name], key, args.timeout)
            (args.out_dir / f"{name}.json").write_text(
                json.dumps(raw, ensure_ascii=False, indent=2) + "\n", encoding="utf-8"
            )
    raws, summaries = aggregate(args.out_dir)
    (args.out_dir / "summary.json").write_text(
        json.dumps(summaries, ensure_ascii=False, indent=2) + "\n", encoding="utf-8"
    )
    print(render_tables(summaries))
    return 0


def main() -> int:
    try:
        return asyncio.run(amain())
    except KeyboardInterrupt:
        return 130


if __name__ == "__main__":
    raise SystemExit(main())
