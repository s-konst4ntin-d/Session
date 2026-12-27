"""Offline-тесты bench/model_bakeoff.py (задача 15, без сети)."""

from __future__ import annotations

import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent.parent / "bench"))

import httpx
import pytest

import model_bakeoff as mb
from llm_latency import RunResult
from session_server.llm import AUTO_REMINDER

SECRET = "super-secret-gateway-key"


def test_messages_use_server_prompts_and_context_size():
    # Задача 15.3: те же подсказки и сборка 06b, что в сервере; контекст ~3 тыс. токенов.
    from session_server.llm import KimiClient
    from session_server.settings import Settings

    context = mb.context_items("Что такое индекс?")
    client = KimiClient(
        Settings(_env_file=None, ai_api_key=None), http_client=httpx.AsyncClient()
    )
    short = client.short_messages(context, context[-1])
    auto = client.auto_messages(context, context[-1])
    prompts = Path(__file__).resolve().parents[1] / "session_server" / "prompts"
    assert short[0]["content"] == (prompts / "answer_short.md").read_text(encoding="utf-8")
    assert auto[0]["content"] == (prompts / "answer_auto.md").read_text(encoding="utf-8")
    assert auto[-1]["content"].endswith(AUTO_REMINDER)
    assert "«Что такое индекс?»" in short[-1]["content"]
    assert [m["role"] for m in short] == ["system", "user"]
    tokens = sum(len(m["content"]) for m in short) / 3.5
    assert 2000 < tokens < 4500


def test_case_sets_match_task():
    # Задача 15.3: hotkey — 20 запросов (5 качественных), auto — 20: 5 «ага» и 15 вопросов.
    assert len(mb.hotkey_questions(20)) == 20
    assert mb.hotkey_questions(20)[:5] == [q.text for q in mb.QUALITY_QUESTIONS]
    cases = mb.auto_cases(20)
    assert len(cases) == 20
    assert [c for c in cases if not c[1]] == [(a, False) for a in mb.ACKS]
    assert sum(1 for _, expected in cases if expected) == 15
    assert len({text for text, _ in cases}) == 20


def test_limits_per_provider_and_budget_guard():
    # Задача 15.3: не более 60 запросов к шлюзу на модель и 100 к локальному.
    for cand in mb.CANDIDATES.values():
        assert cand.hotkey_n + cand.auto_n <= cand.limit
    assert {c.limit for c in mb.CANDIDATES.values() if c.provider == "gateway"} == {60}
    assert {c.limit for c in mb.CANDIDATES.values() if c.provider == "local"} == {100}
    budget = mb.RequestBudget(2)
    budget.take()
    budget.take()
    with pytest.raises(RuntimeError):
        budget.take()


def auto_run(index, text, expected, answer):
    run = RunResult(index=index, question="q", ok=True, text=text, expected_needs_answer=expected,
                    ttft=1.0, total=2.0, header_done=1.0, first_event=0.5)
    if answer:
        run.answer_ttft = 1.4
    run.empty = not text
    return run


def test_summarize_auto_strict_header_and_conservative_accuracy():
    # Задача 15.3: корректность заголовка — по строгому разбору сервера; нарушение
    # формата = «ответ не нужен» (как в AnswerManager), поэтому для вопроса это ошибка.
    ok_yes = 'AUTO/1 {"needs_answer":true,"needs_search":false,"search_query":""}\nОтвет.'
    ok_no = 'AUTO/1 {"needs_answer":false,"needs_search":false,"search_query":""}'
    runs = [
        auto_run(0, ok_yes, True, True),
        auto_run(1, "Вы: сразу ответ без заголовка", True, False),   # формат нарушен
        auto_run(2, ok_no, False, False),
        auto_run(3, ok_yes, False, True),                             # лишний ответ на «ага»
        auto_run(4, 'AUTO/1 {"needs_answer":true,"needs_search":false,"search_query":""}\n', True, False),
    ]
    s = mb.summarize_auto(runs)
    assert s["header_valid_count"] == "4/5"
    assert s["needs_answer_correct_count"] == "3/5"          # 0, 2 и 4 (решение верное, тело пустое)
    assert s["questions_answered_count"] == "2/3"            # 0 и 4 (тело пустое)
    assert s["acks_skipped_count"] == "1/2"
    assert s["empty_answers"] == 1
    assert s["answer_ttft_s"]["p50"] == 1.4


def test_end_to_end_against_goals():
    # Задача 15.4: ASR p50/p95 из этапа 0 + TTFT; цели p50 ≤ 4 с, p95 ≤ 6 с.
    ok = mb.end_to_end({"p50": 1.0, "p95": 2.0})
    assert ok["p50_s"] == pytest.approx(1.361) and ok["p95_s"] == pytest.approx(2.778)
    assert ok["p50_ok"] and ok["p95_ok"]
    bad = mb.end_to_end({"p50": 3.7, "p95": 5.3})
    assert bad["p50_ok"] is False and bad["p95_ok"] is False
    assert mb.end_to_end({"p50": float("nan"), "p95": float("nan")})["p50_s"] is None


def test_quality_flags_detect_trap_context_and_format():
    inv, versions, _, call, days = mb.QUALITY_QUESTIONS
    assert mb.quality_flags(inv, "Да, уже отправил.")["possible_invention"] is True
    assert mb.quality_flags(inv, "Нет, пока не отправил — сделаю сегодня.")["possible_invention"]
    assert mb.quality_flags(versions, "Не помню, уточню.")["possible_invention"] is False
    assert mb.quality_flags(versions, "Сейчас 15.4.")["possible_invention"] is True
    assert mb.quality_flags(call, "Завтра в одиннадцать.")["has_expected"] is True
    assert mb.quality_flags(days, "Не помню.")["has_expected"] is False
    flags = mb.quality_flags(days, "Около четырёх дней. Раз. Два. **Три**.")
    assert flags["markdown"] and flags["sentences"] == 4


# ---------- прогон на поддельном транспорте ----------


def fake_transport(seen: list[dict], *, models=None, fail_after=None):
    """Эмулирует /models и потоковый chat/completions: reasoning, затем content."""
    counter = {"posts": 0}

    def sse(events):
        return "".join(f"data: {json.dumps(e)}\n\n" for e in events) + "data: [DONE]\n\n"

    def handler(request: httpx.Request) -> httpx.Response:
        if request.method == "GET":
            data = [{"id": m} for m in (models if models is not None else [
                "qwen3.8-flash-next", "kimi-k2.5", "claude-haiku-5-5"])]
            return httpx.Response(200, json={"data": data})
        counter["posts"] += 1
        body = json.loads(request.content)
        seen.append({"headers": dict(request.headers), "body": body})
        if fail_after is not None and counter["posts"] > fail_after:
            return httpx.Response(500, text="gateway down")
        last = body["messages"][-1]["content"]
        if "AUTO/1" in body["messages"][0]["content"]:
            refusal = any(f"«{ack}»" in last for ack in mb.ACKS)
            header = (
                'AUTO/1 {"needs_answer":false,"needs_search":false,"search_query":""}' if refusal
                else 'AUTO/1 {"needs_answer":true,"needs_search":false,"search_query":""}\n'
            )
            parts = [header] if refusal else [header, "Краткий ответ."]
        else:
            parts = ["Краткий ", "ответ."]
        events = [{"choices": [{"delta": {"reasoning_content": "думаю"}}]}]
        events += [{"choices": [{"delta": {"content": p}}]} for p in parts]
        events.append({"choices": [], "usage": {"prompt_tokens": 3000, "completion_tokens": 20}})
        return httpx.Response(200, text=sse(events))

    return httpx.MockTransport(handler)


@pytest.mark.asyncio
async def test_local_candidate_full_run_sends_no_key_and_applies_extra_body():
    # Задача 15.3: 40 последовательных запросов, без ключа, enable_thinking=false,
    # reasoning не засчитывается в TTFT видимого content.
    seen: list[dict] = []
    raw = await mb.run_candidate(
        mb.CANDIDATES["qwen-local"], "", 30, transport=fake_transport(seen)
    )
    assert raw["requests_used"] == 40 == len(seen)
    assert all("authorization" not in s["headers"] for s in seen)
    assert all(s["body"]["chat_template_kwargs"] == {"enable_thinking": False} for s in seen)
    assert all(s["body"]["model"] == "qwen3.8-flash-next" for s in seen)
    summary = mb.candidate_summary(raw)
    assert summary["hotkey"]["reasoning_ratio"] == 1.0
    assert summary["hotkey"]["ttft_s"]["p50"] >= summary["hotkey"]["first_event_s"]["p50"]
    assert summary["auto"]["header_valid_count"] == "20/20"
    assert summary["auto"]["needs_answer_correct_count"] == "20/20"
    assert summary["auto"]["acks_skipped_count"] == "5/5"
    assert "qwen-local" in mb.render_tables([summary])


@pytest.mark.asyncio
async def test_gateway_candidate_sends_key_but_raw_json_does_not_contain_it():
    # Задача 15.5: ключ только в заголовке запроса, в сырой JSON и таблицу он не попадает.
    seen: list[dict] = []
    cand = mb.Candidate("kimi-k2.5", mb.GATEWAY_BASE, "kimi-k2.5", "gateway", hotkey_n=2, auto_n=4)
    raw = await mb.run_candidate(cand, SECRET, 30, transport=fake_transport(seen))
    assert raw["requests_used"] == 6
    assert all(s["headers"]["authorization"] == f"Bearer {SECRET}" for s in seen)
    dumped = json.dumps(raw, ensure_ascii=False) + mb.render_tables([mb.candidate_summary(raw)])
    assert SECRET not in dumped


@pytest.mark.asyncio
async def test_unavailable_model_is_recorded_not_skipped():
    # Задача 15, критерии: недоступная модель отмечается в результате.
    seen: list[dict] = []
    raw = await mb.run_candidate(
        mb.CANDIDATES["claude-sonnet-5-5"], SECRET, 30, transport=fake_transport(seen, models=["x"])
    )
    assert raw["unavailable"] and not seen
    table = mb.render_tables([mb.candidate_summary(raw)])
    assert "недоступна" in table and "claude-sonnet-5-5" in table


@pytest.mark.asyncio
async def test_run_aborts_after_consecutive_errors_to_save_budget():
    # Защита лимита шлюза: три ошибки подряд прерывают кандидата.
    seen: list[dict] = []
    raw = await mb.run_candidate(
        mb.CANDIDATES["kimi-k2.5"], SECRET, 30, transport=fake_transport(seen, fail_after=2)
    )
    assert "aborted" in raw
    assert raw["requests_used"] == 5 == len(seen)
    assert mb.candidate_summary(raw)["aborted"]
