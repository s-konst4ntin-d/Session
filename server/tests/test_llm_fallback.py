"""Offline-проверки задачи 19.2: запасная модель при перегрузке основной (hedged request).

Сеть не используется: потоки провайдеров — фейки с управляемыми задержками, а
проверка формата запроса к запасной модели — через httpx.MockTransport.
"""

from __future__ import annotations

import asyncio
import json
import logging
import time

import httpx
import pytest
from pydantic import SecretStr

from session_server.llm import DetailsChunk, KimiClient, LlmError, LlmTimeout
from session_server.settings import Settings
from tests.test_auto_search import FakeSearch, finish, header, item, make_manager

LOCAL = "http://llm.lan:8000/v1"
GATEWAY = "https://llm-gateway.example.com/v1"
NO_THINK = {"chat_template_kwargs": {"enable_thinking": False}}
AUTO_OK = [header(), "Ответ."]


def settings(**values) -> Settings:
    values.setdefault("ai_api_key", None)
    values.setdefault("ai_api_base", LOCAL)
    values.setdefault("ai_model", "main")
    values.setdefault("ai_extra_body", NO_THINK)
    values.setdefault("ai_fallback_model", "fb")
    values.setdefault("ai_fallback_after_s", 0.05)
    values.setdefault("ai_details_fallback_after_s", 0.05)
    return Settings(_env_file=None, **values)


class Plan:
    """Поведение фейкового потока: пауза до первого куска, куски, пауза между, ошибка."""

    def __init__(self, delay=0.0, pieces=("Ответ.",), gap=0.0, error=None) -> None:
        self.delay = delay
        self.pieces = pieces
        self.gap = gap
        self.error = error


class Providers:
    """Подменяет KimiClient._stream_payload; провайдер определяется по payload['model']."""

    def __init__(self, **plans: Plan) -> None:
        self.plans = plans
        self.started: list[str] = []
        self.finished: list[str] = []
        self.closed: list[str] = []

    def install(self, client: KimiClient) -> KimiClient:
        client._stream_payload = self.stream  # type: ignore[method-assign]
        return client

    async def stream(self, payload, *, api_base=None, api_key=False):
        model = payload["model"]
        plan = self.plans[model]
        self.started.append(model)
        try:
            await asyncio.sleep(plan.delay)
            if plan.error is not None:
                raise plan.error
            for piece in plan.pieces:
                yield piece
                await asyncio.sleep(plan.gap)
            self.finished.append(model)
        finally:
            self.closed.append(model)


def client_with(providers: Providers, **values) -> KimiClient:
    return providers.install(KimiClient(settings(**values), http_client=httpx.AsyncClient()))


def target():
    return item("u_remote_1", "Что такое индекс?")


async def collect(stream) -> list:
    return [piece async for piece in stream]


# ---------- настройки ----------


def test_fallback_settings_defaults_and_key_rules():
    # 19.2.1: по умолчанию выключено, пороги 3,0 и 5,0 с; ключ основного шлюза уходит
    # запасной только на тот же адрес; параметры тела основной модели не наследуются.
    s = Settings(_env_file=None, ai_fallback_model="", ai_extra_body=NO_THINK)
    assert not s.fallback_enabled
    assert s.ai_fallback_after_s == 3.0 and s.ai_details_fallback_after_s == 5.0
    same = Settings(
        _env_file=None, ai_api_base=GATEWAY, ai_api_key=SecretStr("k"),
        ai_fallback_model="kimi-k2.5", ai_extra_body=NO_THINK,
        ai_fallback_extra_body='{"reasoning_effort":"none"}',
    )
    assert same.fallback_enabled and same.fallback_api_key.get_secret_value() == "k"
    assert same.ai_fallback_extra_body == {"reasoning_effort": "none"}
    other = Settings(
        _env_file=None, ai_api_base=LOCAL, ai_api_key=SecretStr("main-key"),
        ai_fallback_api_base=GATEWAY, ai_fallback_model="kimi-k2.5",
    )
    assert other.fallback_api_base == GATEWAY and other.fallback_api_key is None
    own = Settings(
        _env_file=None, ai_api_base=LOCAL, ai_fallback_api_base=GATEWAY,
        ai_fallback_api_key=SecretStr("gw"), ai_fallback_model="kimi-k2.5",
    )
    assert own.fallback_api_key.get_secret_value() == "gw"
    # Пустое значение в .env = «не задано».
    assert Settings(_env_file=None, ai_fallback_extra_body="").ai_fallback_extra_body == {}


# ---------- п. 2.2: hedged request ----------


@pytest.mark.asyncio
async def test_fast_primary_does_not_start_fallback():
    # 19.2.6: основная ответила быстрее порога → запасная не вызывается.
    providers = Providers(main=Plan(delay=0.01, pieces=("Ответ.",)), fb=Plan())
    client = client_with(providers, ai_fallback_after_s=0.3)
    assert await collect(client.stream((), target())) == ["Ответ."]
    assert providers.started == ["main"]
    assert client.provider_wins_total == {"основная": 1, "запасная": 0}
    assert client.fallback_started_total == 0


@pytest.mark.asyncio
async def test_silent_primary_fallback_starts_wins_and_primary_is_cancelled(caplog):
    # 19.2.2/.4/.6: основная молчит дольше порога → запасная запущена, выигрывает,
    # поток основной закрыт, не дойдя до конца; INFO-лог называет провайдера, без текста.
    providers = Providers(main=Plan(delay=5.0), fb=Plan(delay=0.01, pieces=("Из ", "запасной.")))
    client = client_with(providers)
    started = time.monotonic()
    with caplog.at_level(logging.INFO, logger="session_server.llm"):
        pieces = await collect(client.stream((), target()))
    assert "".join(pieces) == "Из запасной."
    assert time.monotonic() - started < 1.0
    assert providers.started == ["main", "fb"]
    assert "main" in providers.closed and "main" not in providers.finished
    assert client.provider_wins_total == {"основная": 0, "запасная": 1}
    assert client.fallback_started_total == 1
    log = "\n".join(record.getMessage() for record in caplog.records)
    assert "провайдер=запасная" in log and "основная=нет" in log
    assert "Из запасной" not in log


@pytest.mark.asyncio
async def test_primary_answers_before_started_fallback_and_fallback_is_cancelled():
    # 19.2.2/.6: запасная запущена, но основная ответила раньше → запасная отменена.
    providers = Providers(
        main=Plan(delay=0.15, pieces=("Основная.",)), fb=Plan(delay=5.0, pieces=("Запасная.",))
    )
    client = client_with(providers)
    assert await collect(client.stream((), target())) == ["Основная."]
    assert providers.started == ["main", "fb"]
    assert "fb" in providers.closed and "fb" not in providers.finished
    assert client.provider_wins_total == {"основная": 1, "запасная": 0}


@pytest.mark.asyncio
async def test_primary_error_starts_fallback_immediately():
    # 19.2.2/.6: ошибка основной → запасная сразу, не дожидаясь порога.
    providers = Providers(
        main=Plan(error=LlmError("HTTP 503", status=503, transient=True)),
        fb=Plan(pieces=("Запасная.",)),
    )
    client = client_with(providers, ai_fallback_after_s=30.0)
    started = time.monotonic()
    assert await collect(client.stream((), target())) == ["Запасная."]
    assert time.monotonic() - started < 1.0
    assert providers.started == ["main", "fb"]
    assert client.provider_wins_total["запасная"] == 1


@pytest.mark.asyncio
async def test_both_fail_raises_primary_error():
    # 19.2.2: если не ответил никто, вызывающий получает ошибку основной (как без запасной).
    providers = Providers(main=Plan(error=LlmTimeout()), fb=Plan(error=LlmError("HTTP 500")))
    client = client_with(providers, ai_fallback_after_s=30.0)
    with pytest.raises(LlmTimeout):
        await collect(client.stream((), target()))
    assert sorted(providers.closed) == ["fb", "main"]


@pytest.mark.asyncio
async def test_fallback_error_does_not_break_slow_primary():
    # 19.2.2: запасная упала, основная всё же ответила (позже порога) — ответ основной.
    providers = Providers(
        main=Plan(delay=0.2, pieces=("Основная.",)), fb=Plan(error=LlmError("HTTP 500"))
    )
    client = client_with(providers)
    assert await collect(client.stream((), target())) == ["Основная."]
    assert client.provider_wins_total["основная"] == 1


@pytest.mark.asyncio
async def test_mechanism_disabled_with_empty_fallback_model():
    # 19.2.1/.6: пустой AI_FALLBACK_MODEL — запасная никогда не вызывается.
    providers = Providers(main=Plan(delay=0.2, pieces=("Медленно.",)), fb=Plan())
    client = client_with(providers, ai_fallback_model="")
    assert await collect(client.stream((), target())) == ["Медленно."]
    assert providers.started == ["main"]
    assert client.provider_wins_total == {"основная": 0, "запасная": 0}


@pytest.mark.asyncio
async def test_whitespace_first_piece_is_not_a_visible_token():
    # 19.2.2: «видимый токен» — непробельный: пустые куски порог не сбрасывают.
    providers = Providers(
        main=Plan(pieces=("\n", "  "), gap=0.3), fb=Plan(delay=0.01, pieces=("Запасная.",))
    )
    client = client_with(providers)
    assert await collect(client.stream((), target())) == ["Запасная."]
    assert client.provider_wins_total["запасная"] == 1


@pytest.mark.asyncio
async def test_auto_header_without_lf_is_not_ready_but_refusal_without_lf_is_answer():
    # 19.2.2: для AUTO/1 «видимое» — конец заголовка (LF). Неполный заголовок за порог →
    # запасная; а завершённый отказ без LF и без тела — полноценный ответ основной.
    partial = ['AUTO/1 {"needs_answer":true,', '"needs_search":false,"search_query":""}\n', "Тело."]
    providers = Providers(main=Plan(pieces=partial, gap=0.3), fb=Plan(pieces=AUTO_OK))
    client = client_with(providers)
    assert "".join(await collect(client.stream_auto((), target()))) == "".join(AUTO_OK)
    assert client.provider_wins_total["запасная"] == 1
    assert "main" in providers.closed and "main" not in providers.finished

    refusal = header(answer=False).rstrip("\n")
    providers = Providers(main=Plan(pieces=(refusal,)), fb=Plan(pieces=AUTO_OK))
    client = client_with(providers, ai_fallback_after_s=0.3)
    assert await collect(client.stream_auto((), target())) == [refusal]
    assert providers.started == ["main"]


@pytest.mark.asyncio
async def test_details_use_their_own_threshold():
    # 19.2.3: для подробностей действует AI_DETAILS_FALLBACK_AFTER_S, а не порог краткого
    # ответа (0,05 с): основная отвечает через 0,15 с, порог подробностей 0,5 с → запасная
    # не запускается; при пороге подробностей 0,05 с и молчащей основной — запускается.
    pieces = ('DETAILS/1 {"corrected":false}\n', "Текст.")
    providers = Providers(main=Plan(delay=0.15, pieces=pieces), fb=Plan(delay=5.0, pieces=pieces))
    client = client_with(providers, ai_details_fallback_after_s=0.5)
    chunks = await collect(client.stream_details((), target(), "кратко", []))
    assert chunks == [DetailsChunk(False), DetailsChunk(None, "Текст.")]
    assert providers.started == ["main"]

    providers = Providers(main=Plan(delay=5.0, pieces=pieces), fb=Plan(delay=0.01, pieces=pieces))
    client = client_with(providers, ai_details_fallback_after_s=0.05)
    chunks = await collect(client.stream_details((), target(), "кратко", []))
    assert chunks == [DetailsChunk(False), DetailsChunk(None, "Текст.")]
    assert providers.started == ["main", "fb"] and client.provider_wins_total["запасная"] == 1


# ---------- отмена ----------


@pytest.mark.asyncio
async def test_cancelling_consumer_closes_both_streams():
    # 19.2.6: отмена запроса вызывающим закрывает оба потока.
    providers = Providers(main=Plan(delay=30.0), fb=Plan(delay=30.0))
    client = client_with(providers)
    task = asyncio.create_task(collect(client.stream_auto((), target())))
    await asyncio.sleep(0.2)
    assert providers.started == ["main", "fb"]
    task.cancel()
    with pytest.raises(asyncio.CancelledError):
        await task
    assert sorted(providers.closed) == ["fb", "main"]


@pytest.mark.asyncio
async def test_aclose_of_stream_closes_both_streams():
    # 19.2.6: aclose() генератора (так закрывает AnswerManager) закрывает оба потока.
    providers = Providers(
        main=Plan(delay=30.0), fb=Plan(delay=0.01, pieces=("Раз.", "Два."), gap=30.0)
    )
    client = client_with(providers)
    stream = client.stream((), target())
    assert await anext(stream) == "Раз."
    await stream.aclose()
    assert sorted(providers.closed) == ["fb", "main"]


@pytest.mark.asyncio
async def test_new_question_cancels_hedged_request_and_closes_both_streams():
    # 19.2.6: новый вопрос вытесняет автоответ в AnswerManager — оба потока первого
    # запроса (основная и запасная) закрыты.
    providers = Providers(main=Plan(delay=30.0), fb=Plan(delay=30.0))
    client = client_with(providers)
    manager, _ = make_manager(client, FakeSearch(), details=False)
    manager.context.clear()
    manager.context.add(item("u_remote_1", "Что такое индекс в базе данных?", at=0.0))
    await manager.handle_auto_final("u_remote_1")
    await asyncio.sleep(0.2)
    assert providers.started == ["main", "fb"]
    manager.context.add(item("u_remote_2", "Почему небо голубого цвета днём?", at=20.0))
    await manager.handle_auto_final("u_remote_2")
    await asyncio.sleep(0.05)
    # Закрыты оба потока первого запроса (второй запрос ещё идёт).
    assert sorted(providers.closed[:2]) == ["fb", "main"]
    assert providers.started[2] == "main"
    await manager.close()
    assert len(providers.closed) == len(providers.started)


@pytest.mark.asyncio
async def test_hedged_auto_answer_end_to_end_in_manager():
    # 19.2.2: через AnswerManager — медленная основная, запасная даёт AUTO/1 и тело,
    # клиент WS получает обычный answer_delta/answer_done.
    providers = Providers(main=Plan(delay=30.0), fb=Plan(delay=0.01, pieces=AUTO_OK))
    client = client_with(providers)
    manager, messages = make_manager(client, FakeSearch(), details=False)
    await manager.handle_auto_final("u_remote_1")
    await finish(manager)
    assert [m["type"] for m in messages] == ["answer_started", "answer_delta", "answer_done"]
    assert messages[-1]["short"] == "Ответ."
    await manager.close()


# ---------- формат запроса к запасной модели ----------


@pytest.mark.asyncio
async def test_fallback_request_uses_own_provider_key_model_and_extra_body():
    # 19.2.1/.5: запасной запрос идёт на свой адрес со своим ключом и своим extra_body
    # (reasoning_effort), без параметров основной модели; основной запрос — без ключа.
    calls: list[tuple[str, dict, dict]] = []
    local_cancelled = asyncio.Event()

    async def handler(request: httpx.Request) -> httpx.Response:
        calls.append((request.url.host, dict(request.headers), json.loads(request.content)))
        if request.url.host == "llm.lan":
            try:
                await asyncio.sleep(30)
            except asyncio.CancelledError:
                local_cancelled.set()
                raise
        body = 'data: {"choices":[{"delta":{"content":"Ответ."}}]}\n\ndata: [DONE]\n\n'
        return httpx.Response(200, text=body)

    http = httpx.AsyncClient(transport=httpx.MockTransport(handler))
    client = KimiClient(
        settings(
            ai_model="qwen3.8-flash-next",
            ai_fallback_api_base=GATEWAY,
            ai_fallback_api_key=SecretStr("gw-key"),
            ai_fallback_model="kimi-k2.5",
            ai_fallback_extra_body='{"reasoning_effort":"none"}',
        ),
        http_client=http,
    )
    assert await collect(client.stream((), target())) == ["Ответ."]
    assert local_cancelled.is_set()
    by_host = {host: (headers, body) for host, headers, body in calls}
    local_headers, local_body = by_host["llm.lan"]
    gw_headers, gw_body = by_host["llm-gateway.example.com"]
    assert "authorization" not in local_headers
    assert local_body["model"] == "qwen3.8-flash-next" and local_body["chat_template_kwargs"]
    assert gw_headers["authorization"] == "Bearer gw-key"
    assert gw_body["model"] == "kimi-k2.5" and gw_body["reasoning_effort"] == "none"
    assert "chat_template_kwargs" not in gw_body
    assert gw_body["messages"] == local_body["messages"] and gw_body["stream"] is True
    await http.aclose()
