"""FastAPI-приложение задачи 05: авторизованный /ws и /healthz."""

from __future__ import annotations

import asyncio
import hmac
import json
import logging
from collections.abc import AsyncIterator
from contextlib import asynccontextmanager

from fastapi import FastAPI, WebSocket, WebSocketDisconnect
from fastapi.responses import JSONResponse, Response
from pydantic import ValidationError

from .asr import AsrService, GigaAmClient
from .llm import KimiClient
from .logging_config import configure_logging
from .protocol import CLIENT_MESSAGE_ADAPTER, Hello
from .registry import SessionRegistry
from .search import SearchClient
from .session import Connection, Session
from .settings import Settings, get_settings
from .vad import SileroOnnx

logger = logging.getLogger(__name__)
MAX_TEXT_BYTES = 256 * 1024
MAX_BINARY_BYTES = 1296


def authorized(websocket: WebSocket, settings: Settings) -> bool:
    """Bearer только при Upgrade; сравнение секретов в постоянном времени."""
    configured = settings.session_token
    if configured is None or not configured.get_secret_value():
        logger.error("SESSION_TOKEN не задан: WebSocket-подключения запрещены")
        return False
    header = websocket.headers.get("authorization", "")
    scheme, separator, supplied = header.partition(" ")
    if not separator or scheme.lower() != "bearer" or not supplied:
        return False
    return hmac.compare_digest(
        supplied.encode("utf-8"), configured.get_secret_value().encode("utf-8")
    )


def create_app(
    settings: Settings | None = None,
    *,
    asr_service: AsrService | None = None,
    model_factory=SileroOnnx,
    answer_client=None,
    search_client=None,
) -> FastAPI:
    configure_logging()
    settings = settings or get_settings()
    owns_asr = asr_service is None
    owns_answer_client = answer_client is None
    owns_search_client = search_client is None

    @asynccontextmanager
    async def lifespan(app: FastAPI) -> AsyncIterator[None]:
        service = asr_service
        if service is None:
            client = GigaAmClient(
                settings.asr_base_url, settings.asr_model, settings.asr_timeout_s
            )
            service = AsrService(
                client, health_interval_s=settings.asr_health_interval_s
            )
        app.state.asr = service
        app.state.answer_client = answer_client or KimiClient(settings)
        app.state.search_client = search_client or SearchClient(settings)

        async def dispose(session: Session) -> None:
            app.state.asr.unsubscribe(session.asr_status_changed)
            await session.close()

        app.state.sessions = SessionRegistry(settings.session_orphan_ttl_s, dispose)
        app.state.model_factory = (
            model_factory
            if model_factory is not SileroOnnx
            else lambda: SileroOnnx(settings.vad_model_path)
        )
        # Прогрев только у приложения, созданного с реальным клиентом.
        # Внедрённый тестовый сервис управляет своим жизненным циклом сам.
        if owns_asr:
            await service.start()
        yield
        await app.state.sessions.close_all()
        if owns_asr:
            await service.close()
        if owns_answer_client:
            await app.state.answer_client.close()
        if owns_search_client:
            await app.state.search_client.close()

    app = FastAPI(title="Session ASR", lifespan=lifespan)
    app.state.settings = settings

    @app.get("/healthz")
    async def healthz() -> JSONResponse:
        return JSONResponse(
            {"status": "ok", "asr": app.state.asr.status}
        )

    @app.websocket("/ws")
    async def websocket_endpoint(websocket: WebSocket) -> None:
        if not authorized(websocket, settings):
            # Starlette отвечает HTTP 401 до accept(), как требует протокол §1.1.
            await websocket.send_denial_response(Response(status_code=401))
            return
        await websocket.accept()
        session: Session | None = None
        connection: Connection | None = None
        # False: нормальное завершение или внутренняя ошибка — сессия очищается
        # сразу; True: обрыв/тайм-аут — сессия ждёт возобновления (задача 11).
        keep_session = False
        registry: SessionRegistry = app.state.sessions
        send_lock = asyncio.Lock()

        async def send(message: dict) -> None:
            # model_dump исключает None; ensure_ascii=false соответствует протоколу.
            payload = json.dumps(message, ensure_ascii=False, separators=(",", ":"))
            async with send_lock:
                await websocket.send_text(payload)

        try:
            try:
                raw = await asyncio.wait_for(
                    websocket.receive(), timeout=settings.hello_timeout_s
                )
            except TimeoutError:
                await websocket.close(code=4000)
                return
            if raw.get("type") != "websocket.receive" or raw.get("text") is None:
                await websocket.close(code=1002)
                return
            if len(raw["text"].encode("utf-8")) > MAX_TEXT_BYTES:
                await websocket.close(code=1009)
                return
            try:
                hello_data = json.loads(raw["text"])
            except json.JSONDecodeError:
                await websocket.close(code=1002)
                return
            if isinstance(hello_data, dict) and hello_data.get("type") == "hello":
                version = hello_data.get("version")
                if type(version) is int and version != 1:
                    await websocket.close(code=4402)
                    return
            try:
                message = CLIENT_MESSAGE_ADAPTER.validate_python(hello_data)
                if not isinstance(message, Hello):
                    raise ValueError("первым сообщением должен быть hello")
            except (ValidationError, ValueError):
                await websocket.close(code=1002)
                return
            if message.session_id is not None:
                # Возобновление (протокол §1.2): неизвестная или истёкшая сессия — 4404,
                # клиент открывает новое соединение с обычным hello.
                session = registry.get(message.session_id)
                if session is None:
                    logger.info("Возобновление отклонено: сессия не найдена или истекла")
                    await websocket.close(code=4404)
                    return
                connection = Connection(send, close=lambda: websocket.close(code=4000))
                # Подключение подменяется синхронно (до первого await). Обработчик
                # прежнего сокета мог ещё выполнять handle_audio/handle_text: гонка
                # безопасна (дубликаты seq отбрасываются), он выйдет из цикла по
                # проверке session.connection is connection.
                previous = session.attach(connection)
                registry.adopt(session)
                if previous is not None and previous.close is not None:
                    # Прежнее подключение ещё не признано оборванным: вытесняем его.
                    try:
                        await previous.close()
                    except Exception:
                        pass
                keep_session = True
                await session.resume_connection(message)
            else:
                session = Session(
                    settings,
                    app.state.asr,
                    send,
                    app.state.model_factory,
                    app.state.answer_client,
                    app.state.search_client,
                )
                connection = session.connection
                connection.close = lambda: websocket.close(code=4000)
                registry.add(session)
                app.state.asr.subscribe(session.asr_status_changed)
                keep_session = True
                await session.initialize(message)
            while not session.closed and session.connection is connection:
                timeout = (
                    settings.active_idle_timeout_s
                    if session.state == "active"
                    else settings.passive_idle_timeout_s
                )
                try:
                    raw = await asyncio.wait_for(websocket.receive(), timeout=timeout)
                except TimeoutError:
                    await websocket.close(code=4000)
                    break
                if raw["type"] == "websocket.disconnect":
                    break
                if session.connection is not connection:
                    break  # вытеснено возобновлением с нового сокета
                if raw.get("text") is not None:
                    if len(raw["text"].encode("utf-8")) > MAX_TEXT_BYTES:
                        await websocket.close(code=1009)
                        break
                    message = await session.handle_text(raw["text"])
                    if message is not None and message.type == "stop":
                        keep_session = False
                        await session.close()
                        await websocket.close(code=1000)
                        break
                elif raw.get("bytes") is not None:
                    data = raw["bytes"]
                    if len(data) > MAX_BINARY_BYTES:
                        await websocket.close(code=1009)
                        break
                    await session.handle_audio(data)
                else:
                    await websocket.close(code=1002)
                    break
        except WebSocketDisconnect:
            pass
        except Exception:
            keep_session = False
            logger.exception("Внутренняя ошибка WebSocket-сессии")
            try:
                await websocket.close(code=1011)
            except RuntimeError:
                pass
        except asyncio.CancelledError:
            keep_session = False
            raise
        finally:
            if session is not None:
                if session.closed or not keep_session:
                    await registry.remove(session)
                elif connection is not None and session.detach(connection):
                    registry.orphan(session)
                # Иначе подключение вытеснено возобновлением: сессией владеет новое.

    return app


app = create_app()
