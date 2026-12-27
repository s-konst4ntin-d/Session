"""Offline-проверки задачи 15: провайдеры модели и устойчивость подробностей."""

from __future__ import annotations

import asyncio
import json

import httpx
import pytest
from pydantic import SecretStr

from session_server.context import FinalUtterance
from session_server.llm import DetailsChunk, KimiClient, LlmError, LlmTimeout
from session_server.protocol import RetrySearch
from session_server.search import SearchOutcome
from session_server.settings import Settings
from tests.test_auto_search import FakeAutoLlm, FakeSearch, finish, header, make_manager, start_auto

LOCAL = "http://llm.lan:8000/v1"
GATEWAY = "https://llm-gateway.example.com/v1"
NO_THINK = {"chat_template_kwargs": {"enable_thinking": False}}


def settings(**values) -> Settings:
    # Ни .env, ни переменные окружения контейнера (AI_*) не влияют на проверку.
    values.setdefault("ai_api_key", None)
    values.setdefault("ai_api_base", GATEWAY)
    values.setdefault("ai_model", "kimi-k2.5")
    # AI_EXTRA_BODY из .env (Qwen без рассуждений) не должен попадать в проверки.
    values.setdefault("ai_extra_body", {})
    return Settings(_env_file=None, **values)


def sse(text: str) -> str:
    return f'data: {{"choices":[{{"delta":{{"content":{json.dumps(text)}}}}}]}}\n\ndata: [DONE]\n\n'


def target() -> FinalUtterance:
    return FinalUtterance("u_remote_1", "remote", "Что такое индекс?", 0, 1_000_000)


def recording_client(config: Settings, answers=None):
    """KimiClient с MockTransport; возвращает клиент и список (url, headers, body)."""
    calls: list[tuple[str, dict, dict]] = []
    queue = list(answers or [])

    def handler(request: httpx.Request) -> httpx.Response:
        calls.append((str(request.url), dict(request.headers), json.loads(request.content)))
        if queue:
            item = queue.pop(0)
            if isinstance(item, httpx.Response):
                return item
            return httpx.Response(200, text=sse(item))
        return httpx.Response(200, text=sse("Ответ."))

    http = httpx.AsyncClient(transport=httpx.MockTransport(handler))
    return KimiClient(config, http_client=http), calls, http


# ---------- п. 1: провайдеры ----------


def test_details_settings_default_to_main_provider():
    # Задача 15.1: без AI_DETAILS_* подробности идут тем же провайдером и моделью.
    s = settings(ai_api_key=SecretStr("k"), ai_model="m", ai_extra_body=NO_THINK)
    assert s.details_api_base == s.ai_api_base
    assert s.details_model == "m"
    assert s.details_api_key.get_secret_value() == "k"
    assert s.details_extra_body == NO_THINK


def test_details_override_does_not_leak_main_key_to_other_base():
    # Задача 15.1: другой base без собственного ключа вызывается без ключа.
    s = settings(
        ai_api_key=SecretStr("gateway-secret"),
        ai_details_api_base=LOCAL,
        ai_details_model="qwen3.8-flash-next",
    )
    assert s.details_api_base == LOCAL
    assert s.details_api_key is None
    assert s.details_extra_body == {}  # параметры основной модели не переносятся
    s = settings(
        ai_api_key=SecretStr("gateway-secret"),
        ai_details_api_base=LOCAL,
        ai_details_api_key=SecretStr("local-key"),
        ai_details_extra_body=NO_THINK,
    )
    assert s.details_api_key.get_secret_value() == "local-key"
    assert s.details_extra_body == NO_THINK


def test_details_only_model_override_keeps_gateway_key():
    # Задача 15.1: другая модель того же шлюза использует тот же ключ.
    s = settings(ai_api_key=SecretStr("k"), ai_details_model="claude-haiku-5-5")
    assert s.details_api_key.get_secret_value() == "k"
    assert s.details_model == "claude-haiku-5-5"
    assert s.details_extra_body == {}


@pytest.mark.asyncio
async def test_main_provider_without_key_sends_no_authorization_header():
    # Задача 15.1: локальный Qwen работает без ключа, thinking выключен extra_body.
    client, calls, http = recording_client(
        settings(ai_api_base=LOCAL, ai_model="qwen3.8-flash-next", ai_extra_body=NO_THINK)
    )
    pieces = [p async for p in client.stream((target(),), target())]
    assert "".join(pieces) == "Ответ."
    url, headers, body = calls[0]
    assert url == f"{LOCAL}/chat/completions"
    assert "authorization" not in headers
    assert body["model"] == "qwen3.8-flash-next"
    assert body["chat_template_kwargs"] == {"enable_thinking": False}
    await http.aclose()


@pytest.mark.asyncio
async def test_main_provider_with_key_sends_bearer_and_extra_body_cannot_override_model():
    client, calls, http = recording_client(
        settings(ai_api_key=SecretStr("abc"), ai_extra_body={"model": "evil", "x": 1})
    )
    [p async for p in client.stream((target(),), target())]
    _, headers, body = calls[0]
    assert headers["authorization"] == "Bearer abc"
    assert body["model"] == "kimi-k2.5" and body["x"] == 1
    await http.aclose()


@pytest.mark.asyncio
async def test_details_use_separate_provider_model_and_no_main_key():
    # Задача 15.1: AI_DETAILS_* применяются только к вызову подробностей.
    config = settings(
        ai_api_key=SecretStr("gateway-secret"),
        ai_details_api_base=LOCAL,
        ai_details_model="qwen3.8-flash-next",
        ai_details_extra_body=NO_THINK,
    )
    client, calls, http = recording_client(
        config, ['DETAILS/1 {"corrected":false}\nПодробности.', "Краткий ответ."]
    )
    details = [
        p async for p in client.stream_details((target(),), target(), "Кратко.", [])
    ]
    assert "".join(p.text for p in details) == "Подробности."
    url, headers, body = calls[0]
    assert url == f"{LOCAL}/chat/completions"
    assert "authorization" not in headers and "gateway-secret" not in json.dumps(body)
    assert body["model"] == "qwen3.8-flash-next" and "chat_template_kwargs" in body
    # Краткий ответ по-прежнему идёт основным провайдером.
    [p async for p in client.stream((target(),), target())]
    url, headers, body = calls[1]
    assert url == f"{GATEWAY}/chat/completions"
    assert headers["authorization"] == "Bearer gateway-secret"
    assert body["model"] == "kimi-k2.5" and "chat_template_kwargs" not in body
    await http.aclose()


# ---------- п. 2: классификация сбоев шлюза ----------


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "response,transient,status",
    [
        (httpx.Response(500, text="boom"), True, 500),
        (httpx.Response(502, text="bad gateway"), True, 502),
        (httpx.Response(400, text='{"error":"Text content is empty"}'), True, 400),
        (httpx.Response(400, text='{"error":"bad request"}'), False, 400),
        (httpx.Response(401, text="unauthorized"), False, 401),
        (httpx.Response(429, text="slow down"), False, 429),
    ],
)
async def test_http_errors_are_classified_without_leaking_body(response, transient, status):
    # Задача 15.2: повторяются только 5xx и 400 «text content is empty».
    client, _, http = recording_client(settings(ai_api_key=SecretStr("k")), [response])
    with pytest.raises(LlmError) as info:
        [p async for p in client.stream((target(),), target())]
    assert info.value.transient is transient and info.value.status == status
    assert response.text not in str(info.value)
    await http.aclose()


# ---------- п. 2: подробности в AnswerManager ----------


class DetailsLlm(FakeAutoLlm):
    """Подробности: элементы — исключения или куски; один элемент списка на попытку."""

    async def stream_details(self, context, utterance, short, sources):
        index = min(len(self.details_calls), len(self.details_streams) - 1)
        self.details_calls.append((context, utterance, short, sources))
        for piece in self.details_streams[index]:
            if isinstance(piece, BaseException):
                raise piece
            yield piece


def gateway_error() -> LlmError:
    return LlmError("HTTP 502", status=502, transient=True)


def details_manager(details_streams):
    llm = DetailsLlm([[header(search=True, query="индекс"), "Краткий ответ."]], details_streams)
    manager, messages = make_manager(llm, FakeSearch([SearchOutcome()]))
    return llm, manager, messages


@pytest.mark.asyncio
async def test_details_gateway_error_is_retried_once_and_then_succeeds():
    # Задача 15.2: один автоповтор при 5xx; пользователь ошибки не видит.
    llm, manager, messages = details_manager([
        [gateway_error()],
        [DetailsChunk(False), DetailsChunk(None, "Подробности.")],
    ])
    await start_auto(manager)
    await finish(manager)
    assert len(llm.details_calls) == 2
    assert not any(m["type"] == "error" for m in messages)
    done = messages[-1]
    assert done["type"] == "answer_done"
    assert done["short"] == "Краткий ответ." and done["details"] == "Подробности."
    assert done["without_sources"] is False
    await manager.close()


@pytest.mark.asyncio
async def test_details_failure_keeps_short_and_is_not_llm_unavailable():
    # Задача 15.2: два сбоя подряд — краткий ответ остаётся, подробности помечены
    # «без подробностей», ошибка не llm_*, не больше двух вызовов.
    llm, manager, messages = details_manager([[gateway_error()], [gateway_error()]])
    await start_auto(manager)
    await finish(manager)
    assert len(llm.details_calls) == 2
    errors = [m for m in messages if m["type"] == "error"]
    assert [e["code"] for e in errors] == ["search_unavailable"]
    assert errors[0]["retryable"] is True
    assert errors[0]["message"] == "Подробности временно недоступны"
    assert "Модель ответа недоступна" not in json.dumps(messages, ensure_ascii=False)
    failed = [m for m in messages if m["type"] == "search_status" and m["status"] == "failed"]
    assert failed and failed[0]["message"] == "Подробности временно недоступны"
    done = messages[-1]
    assert done["type"] == "answer_done" and done["short"] == "Краткий ответ."
    assert done["without_sources"] is True and "details" not in done
    assert messages.index(errors[0]) < messages.index(done)
    await manager.close()


@pytest.mark.asyncio
@pytest.mark.parametrize("error", [LlmError("HTTP 401", status=401), LlmTimeout()])
async def test_details_non_transient_error_is_not_retried(error):
    # Задача 15.2: 4xx и тайм-аут не повторяются, но тоже не ломают краткий ответ.
    llm, manager, messages = details_manager([[error], [DetailsChunk(False), DetailsChunk(None, "Не должно.")]])
    await start_auto(manager)
    await finish(manager)
    assert len(llm.details_calls) == 1
    assert not any(m.get("code", "").startswith("llm_") for m in messages)
    assert messages[-1]["type"] == "answer_done" and messages[-1]["without_sources"] is True
    await manager.close()


@pytest.mark.asyncio
async def test_details_failure_after_first_text_is_not_retried():
    # Задача 15.2: после первых дельт повтор продублировал бы текст — его нет.
    llm, manager, messages = details_manager([
        [DetailsChunk(False), DetailsChunk(None, "Начало."), gateway_error()],
        [DetailsChunk(False), DetailsChunk(None, "Повтор.")],
    ])
    await start_auto(manager)
    await finish(manager)
    assert len(llm.details_calls) == 1
    deltas = [m["delta"] for m in messages if m["type"] == "answer_delta" and m["part"] == "details"]
    assert deltas == ["Начало."]
    assert messages[-1]["type"] == "answer_done" and messages[-1]["without_sources"] is True
    await manager.close()


@pytest.mark.asyncio
async def test_retry_search_is_available_after_details_failure():
    # Задача 15.2: search_status=failed позволяет клиенту повторить подробности.
    llm, manager, messages = details_manager([
        [gateway_error()], [gateway_error()],
        [DetailsChunk(False), DetailsChunk(None, "Теперь есть.")],
    ])
    await start_auto(manager)
    await finish(manager)
    request_id = messages[-1]["request_id"]
    await manager.retry_search(RetrySearch(session_id="s_A", request_id=request_id))
    await asyncio.wait_for(manager.requests[request_id].search_task, timeout=1)
    done = messages[-1]
    assert done["type"] == "answer_done" and done["details"] == "Теперь есть."
    assert done["without_sources"] is False
    await manager.close()


# ---------- .env: пустые и некорректные AI_*_EXTRA_BODY ----------


def test_empty_extra_body_env_is_empty_dict_not_startup_error(monkeypatch):
    # Ревью 15: «AI_EXTRA_BODY=» в .env — пустой словарь; AI_DETAILS_EXTRA_BODY= —
    # «не задано» (подробности наследуют основные параметры при той же модели).
    monkeypatch.setenv("AI_EXTRA_BODY", "")
    monkeypatch.setenv("AI_DETAILS_EXTRA_BODY", "  ")
    s = Settings(_env_file=None)
    assert s.ai_extra_body == {}
    assert s.ai_details_extra_body is None and s.details_extra_body == {}


def test_extra_body_env_json_is_parsed_and_invalid_is_rejected(monkeypatch):
    monkeypatch.setenv("AI_EXTRA_BODY", '{"chat_template_kwargs":{"enable_thinking":false}}')
    monkeypatch.setenv("AI_DETAILS_EXTRA_BODY", '{"reasoning_effort":"none"}')
    s = Settings(_env_file=None)
    assert s.ai_extra_body == NO_THINK
    assert s.details_extra_body == {"reasoning_effort": "none"}
    monkeypatch.setenv("AI_EXTRA_BODY", "не json")
    with pytest.raises(ValueError):
        Settings(_env_file=None)
    monkeypatch.setenv("AI_EXTRA_BODY", "[1]")  # не объект
    with pytest.raises(ValueError):
        Settings(_env_file=None)
