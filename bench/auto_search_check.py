#!/usr/bin/env python3
"""Проверка поиска и подробностей на локальном Qwen (задача 16, п. 3, 4, 6).

Режимы (через compose.dev.yml, из каталога server/):
  classify  — по одному запросу AUTO/1 на реплику: точность needs_answer/needs_search
              на 10 фактических, 5 бытовых и 5 «ага»; задержки первого текста.
              uv run --group bench python ../bench/auto_search_check.py classify --label v1
              (--only factual — только 10 фактических вопросов; --only negative — 5 бытовых и 5 «ага»).
  pipeline  — полный конвейер сервера (AnswerManager + KimiClient + SearchClient с
              dev-SearXNG): AUTO/1, поиск, DETAILS/1; метрики первого текста и
              подробностей, соблюдение формата DETAILS/1.
              uv run --group bench python ../bench/auto_search_check.py pipeline --label v2 --count 5

Контекст и вопросы синтетические; данных пользователя нет. Подсказки и сборка
сообщений — серверные (`KimiClient.auto_messages`, `prompts/answer_auto.md`).
Ключ не нужен (локальный Qwen); адрес и extra_body — из AI_API_BASE/AI_EXTRA_BODY.
Бюджет: суммарно не более 60 запросов к модели на задачу; счётчик хранится в
reports/stage2/question_merge_search_raw/requests.json, при исчерпании скрипт отказывается
работать. Результаты каждого прогона — рядом, в <label>_<режим>.json.
"""

from __future__ import annotations

import argparse
import asyncio
import json
import sys
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "server"))
sys.path.insert(0, str(Path(__file__).resolve().parent))

from asr_common import stats  # noqa: E402
from session_server.answer import AnswerManager  # noqa: E402
from session_server.auto_header import AutoFormatInvalid, AutoHeaderParser  # noqa: E402
from session_server.context import FinalUtterance, SessionContext  # noqa: E402
from session_server.llm import KimiClient  # noqa: E402
from session_server.protocol import SetOutputs  # noqa: E402
from session_server.search import SearchClient  # noqa: E402
from session_server.settings import Settings  # noqa: E402

RAW_DIR = ROOT / "reports" / "stage2" / "question_merge_search_raw"
BUDGET_FILE = RAW_DIR / "requests.json"
TOTAL_LIMIT = 60
LOCAL_PREFIX = "http://llm.lan:"

# Вопрос из звонка 2026-11-28 (три фразы одной группы) и ещё девять фактических.
CALL_QUESTION = (
    "Как решения Конституционного Суда РФ и Верховного Суда РФ влияют на толкование и "
    "применение экологических норм? Приведите примеры из судебной практики. "
    "Дополнительно приведите пример из своего опыта."
)
FACTUAL = [
    CALL_QUESTION,
    "Какой срок исковой давности установлен Гражданским кодексом РФ?",
    "Что такое индекс в базе данных и как он работает?",
    "Какие нормативные акты регулируют обработку персональных данных в России?",
    "Приведите примеры из судебной практики по защите прав потребителей.",
    "Когда вступил в силу Федеральный закон о персональных данных?",
    "Как работает протокол TLS при установке соединения?",
    "Какая статистика по безработице в России за прошлый год?",
    "Дайте определение понятия «добросовестный приобретатель» по Гражданскому кодексу.",
    "Как работает алгоритм консенсуса Raft и чем он отличается от Paxos?",
]
EVERYDAY = [
    "Во сколько мы завтра созвонимся?",
    "Ты уже отправил мне презентацию?",
    "Как у тебя дела, всё нормально?",
    "Давай перенесём встречу на пятницу, тебе удобно?",
    "Ты сможешь взять эту задачу на следующей неделе?",
]
ACKS = ["Ага.", "Понятно.", "Так, дальше.", "Угу.", "Хорошо, ясно."]

# Короткий контекст как в реальном звонке (не 2–3 тыс. токенов).
CONTEXT = [
    ("remote", "Добрый день, начнём семинар по экологическому праву."),
    ("mic", "Здравствуйте, я готов отвечать."),
]


class Budget:
    def __init__(self) -> None:
        RAW_DIR.mkdir(parents=True, exist_ok=True)
        self.total = (
            json.loads(BUDGET_FILE.read_text())["total"] if BUDGET_FILE.exists() else 0
        )

    def take(self) -> None:
        if self.total >= TOTAL_LIMIT:
            raise SystemExit(f"Лимит {TOTAL_LIMIT} запросов к модели исчерпан")
        self.total += 1
        BUDGET_FILE.write_text(json.dumps({"total": self.total}))


def make_items(target_text: str) -> tuple[tuple[FinalUtterance, ...], FinalUtterance]:
    items = [
        FinalUtterance(f"u_ctx_{index}", source, text, index * 5_000_000, index * 5_000_000 + 3_000_000)
        for index, (source, text) in enumerate(CONTEXT)
    ]
    start = len(items) * 5_000_000
    target = FinalUtterance("u_remote_target", "remote", target_text, start, start + 3_000_000)
    items.append(target)
    return tuple(items), target


def make_client(budget: Budget, raw_heads: list[dict]) -> tuple[KimiClient, Settings]:
    settings = Settings()
    if not settings.ai_api_base.startswith(LOCAL_PREFIX):
        raise SystemExit("AI_API_BASE не указывает на локальный Qwen: замер остановлен")
    client = KimiClient(settings)
    original = client._stream_payload

    async def counted(payload, **kwargs):
        budget.take()
        head = ""
        started = time.monotonic()
        try:
            async for piece in original(payload, **kwargs):
                if len(head) < 90:
                    head += piece
                yield piece
        finally:
            raw_heads.append({"head": head[:90], "total_s": round(time.monotonic() - started, 3)})

    client._stream_payload = counted  # type: ignore[method-assign]
    return client, settings


async def classify(label: str, only: str) -> None:
    budget = Budget()
    raw_heads: list[dict] = []
    client, settings = make_client(budget, raw_heads)
    cases = [] if only == "negative" else [(text, "factual") for text in FACTUAL]
    if only != "factual":
        cases += [(text, "everyday") for text in EVERYDAY] + [(text, "ack") for text in ACKS]
    rows = []
    for text, kind in cases:
        items, target = make_items(text)
        parser = AutoHeaderParser()
        header = None
        invalid = False
        started = time.monotonic()
        t_header = t_text = None
        body = ""
        stream = client.stream_auto(items, target)
        try:
            async for piece in stream:
                new_header, delta = parser.feed(piece)
                if new_header is not None and header is None:
                    header = new_header
                    t_header = time.monotonic() - started
                if delta.strip() and t_text is None:
                    t_text = time.monotonic() - started
                body += delta
            final = parser.finish()
            header = header or final
        except AutoFormatInvalid:
            invalid = True
        finally:
            await stream.aclose()
        rows.append({
            "kind": kind,
            "text_head": text[:60],
            "valid": not invalid,
            "needs_answer": getattr(header, "needs_answer", None),
            "needs_search": getattr(header, "needs_search", None),
            "query_chars": len(getattr(header, "search_query", "")),
            "header_s": t_header,
            "first_text_s": t_text,
            "total_s": round(time.monotonic() - started, 3),
            "head": raw_heads[-1]["head"] if raw_heads else None,
        })
        print(f"{kind:8} search={rows[-1]['needs_search']} answer={rows[-1]['needs_answer']} "
              f"valid={not invalid} text={t_text and round(t_text, 2)} :: {text[:50]}")
    summary = summarize(rows)
    out = {"label": label, "model": settings.ai_model, "rows": rows, "summary": summary,
           "requests_total_after": budget.total}
    (RAW_DIR / f"{label}_classify.json").write_text(json.dumps(out, ensure_ascii=False, indent=1))
    print(json.dumps(summary, ensure_ascii=False))
    print("requests_total:", budget.total)
    await client.close()


def summarize(rows: list[dict]) -> dict:
    def share(kind: str, field: str, value) -> str:
        subset = [row for row in rows if row["kind"] == kind]
        ok = sum(1 for row in subset if row[field] == value)
        return f"{ok}/{len(subset)}"

    texts = [row["first_text_s"] for row in rows if row["first_text_s"] is not None]
    return {
        "factual_search_true": share("factual", "needs_search", True),
        "everyday_search_false": share("everyday", "needs_search", False),
        "everyday_answer_true": share("everyday", "needs_answer", True),
        "ack_answer_false": share("ack", "needs_answer", False),
        "format_valid": f"{sum(1 for row in rows if row['valid'])}/{len(rows)}",
        "first_text_s": stats(texts),
    }


async def pipeline(label: str, count: int) -> None:
    budget = Budget()
    raw_heads: list[dict] = []
    client, settings = make_client(budget, raw_heads)
    search = SearchClient(settings)
    rows = []
    for text in FACTUAL[:count]:
        items, target = make_items(text)
        context = SessionContext()
        for item in items[:-1]:
            context.add(item)
        context.add(target)
        events: list[tuple[float, dict]] = []
        clock = [time.monotonic()]

        async def send(message, events=events, clock=clock):
            events.append((time.monotonic() - clock[0], message))

        manager = AnswerManager(
            "s_bench", context, client, send, search_client=search,
            details_output=True, auto_answer=True,
        )
        await manager.set_outputs(
            SetOutputs(session_id="s_bench", short=True, details=True, voice=False, auto_answer=True)
        )
        heads_before = len(raw_heads)
        clock[0] = time.monotonic()
        await manager.handle_auto_final(target.utterance_id)
        await asyncio.wait_for(manager.wait_idle(), timeout=90)

        def first(predicate):
            return next((t for t, m in events if predicate(m)), None)

        done = next((m for _, m in reversed(events) if m["type"] == "answer_done"), None)
        details_head = next(
            (h["head"] for h in raw_heads[heads_before:] if h["head"].startswith("DETAILS")), None
        )
        rows.append({
            "text_head": text[:60],
            "auto_head": next((h["head"] for h in raw_heads[heads_before:]
                               if h["head"].startswith("AUTO")), None),
            "details_head": details_head,
            "details_header_ok": bool(details_head) and details_head.startswith('DETAILS/1 {"corrected":'),
            "first_short_s": first(lambda m: m["type"] == "answer_delta" and m["part"] == "short"),
            "sources_s": first(lambda m: m["type"] == "sources"),
            "first_details_s": first(lambda m: m["type"] == "answer_delta" and m["part"] == "details"),
            "done_s": first(lambda m: m["type"] == "answer_done"),
            "sources": next((len(m["items"]) for _, m in events if m["type"] == "sources"), None),
            "details_chars": len(done.get("details", "")) if done else 0,
            "without_sources": done.get("without_sources") if done else None,
            "corrected": done.get("corrected") if done else None,
            "errors": [m.get("code") for _, m in events if m["type"] == "error"],
            "search_statuses": [m["status"] for _, m in events if m["type"] == "search_status"],
        })
        print(json.dumps(rows[-1], ensure_ascii=False))
        await manager.close()
    summary = {
        "details_header_ok": f"{sum(1 for r in rows if r['details_header_ok'])}/{len(rows)}",
        "with_details": f"{sum(1 for r in rows if r['details_chars'] > 0)}/{len(rows)}",
        "first_short_s": stats([r["first_short_s"] for r in rows if r["first_short_s"] is not None]),
        "first_details_s": stats([r["first_details_s"] for r in rows if r["first_details_s"] is not None]),
        "done_s": stats([r["done_s"] for r in rows if r["done_s"] is not None]),
    }
    out = {"label": label, "model": settings.ai_model, "rows": rows, "summary": summary,
           "requests_total_after": budget.total}
    (RAW_DIR / f"{label}_pipeline.json").write_text(json.dumps(out, ensure_ascii=False, indent=1))
    print(json.dumps(summary, ensure_ascii=False))
    print("requests_total:", budget.total)
    await client.close()
    await search.close()


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawTextHelpFormatter)
    sub = parser.add_subparsers(dest="mode", required=True)
    one = sub.add_parser("classify")
    one.add_argument("--label", required=True)
    one.add_argument("--only", choices=["all", "factual", "negative"], default="all")
    two = sub.add_parser("pipeline")
    two.add_argument("--label", required=True)
    two.add_argument("--count", type=int, default=5)
    args = parser.parse_args()
    if args.mode == "classify":
        asyncio.run(classify(args.label, args.only))
    else:
        asyncio.run(pipeline(args.label, args.count))


if __name__ == "__main__":
    main()
