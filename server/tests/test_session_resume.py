"""Offline-проверки задачи 11, часть 2: обрывы связи и возобновление сессии.

Сеть не используется: ASR и модель — фейки, VAD определяет речь по громкости
кадра (детерминированно). Обрыв — закрытие тестового WebSocket; сессия при этом
остаётся в реестре приложения до TTL (SESSION_ORPHAN_TTL_S).
"""

from __future__ import annotations

import asyncio
import time

import numpy as np
import pytest
from fastapi.testclient import TestClient
from starlette.websockets import WebSocketDisconnect

from session_server.answer import AnswerManager
from session_server.app import create_app
from session_server.asr import AsrService
from session_server.context import FinalUtterance, SessionContext
from session_server.protocol import RequestAnswer
from session_server.registry import SessionRegistry
from session_server.session import Connection, Session
from tests.test_answer import FakeStream
from tests.test_long_session import FakeAnswerClient, close_all, feed, make_long_session
from tests.test_session_server import AUTH, FakeAsrClient, frame, settings

LOUD = b"\x00\x40" * 320  # 20 мс громкого сигнала, амплитуда 16384
LOUDER = b"\x00\x50" * 320  # другая амплитуда (20480): вторая реплика
SILENT = b"\x00\x00" * 320
HELLO = {"type": "hello", "version": 1, "client": "test"}


class ContentVad:
    """Речь — кадр с заметной амплитудой; не зависит от порядка вызовов."""

    def probability(self, pcm: bytes) -> float:
        samples = np.frombuffer(pcm, dtype=np.int16)
        return 0.9 if samples.size and int(np.abs(samples).max()) > 1000 else 0.0

    def reset(self) -> None:
        pass


class ScriptedAsr(FakeAsrClient):
    """Текст зависит от амплитуды речи в WAV (черновики и финалы одной реплики
    дают один текст), а не от порядка вызовов."""

    def __init__(self, texts: dict[int, str], delay: float = 0.0) -> None:
        super().__init__()
        self.texts = texts
        self.delay = delay

    async def transcribe(self, wav: bytes) -> str:
        self.calls.append(wav)
        if self.delay:
            await asyncio.sleep(self.delay)
        samples = np.frombuffer(wav[44:], dtype=np.int16)
        return self.texts.get(int(np.abs(samples).max()), "ещё реплика")


class SlowAnswerClient:
    """Модель, которая отвечает с задержкой: ответ завершается после обрыва."""

    def __init__(self, delay: float = 0.0) -> None:
        self.delay = delay

    async def stream(self, context, utterance, summary=""):
        yield "Ответ "
        await asyncio.sleep(self.delay)
        yield "готов."


def make_app(texts=None, ttl: float = 120.0, answer_client=None, asr_delay: float = 0.0):
    asr_client = ScriptedAsr(texts or {}, asr_delay)
    service = AsrService(asr_client, health_interval_s=3600)
    service.status = "ready"
    app = create_app(
        settings(session_orphan_ttl_s=ttl),
        asr_service=service,
        model_factory=ContentVad,
        answer_client=answer_client,
    )
    return app


def wait_until(predicate, timeout: float = 5.0) -> None:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if predicate():
            return
        time.sleep(0.01)
    raise AssertionError("условие не выполнилось за отведённое время")


def read_until(ws, message_type: str, collected: list[dict]) -> dict:
    while True:
        message = ws.receive_json()
        collected.append(message)
        if message["type"] == message_type:
            return message


def open_session(client, ws) -> str:
    """hello → hello_ack, asr_status, start; возвращает session_id."""
    ws.send_json(HELLO)
    ack = ws.receive_json()
    assert ack["type"] == "hello_ack" and "resume" not in ack["features"]
    assert ws.receive_json()["type"] == "asr_status"
    ws.send_json({"type": "start", "session_id": ack["session_id"]})
    return ack["session_id"]


def sync(ws, collected: list[dict] | None = None) -> dict:
    """Ping/pong: все ранее отправленные кадры уже обработаны сервером."""
    ws.send_json({"type": "ping", "ping_id": "p_sync"})
    return read_until(ws, "pong", [] if collected is None else collected)


def resume_hello(session_id: str, **resume) -> dict:
    return {**HELLO, "session_id": session_id, "resume": resume}


def send_frames(ws, source: str, start: int, stop: int, pcm_for) -> None:
    for seq in range(start, stop):
        ws.send_bytes(frame(source, seq, pcm=pcm_for(seq)))


def utterance_pcm(seq: int, first: int, loud: bytes = LOUD) -> bytes:
    """40 кадров речи с номера first, затем тишина."""
    return loud if first <= seq < first + 40 else SILENT


def test_resume_within_ttl_resends_frames_drops_duplicates_keeps_transcript():
    # Задача 11.2.1–2: разрыв → возобновление в пределах TTL; досылка, дубликаты
    # отброшены, порядок сохранён, транскрипт без потерь; hello_ack — тот же session_id,
    # features с resume, текущий ack_seq.
    app = make_app(texts={16384: "первая реплика", 20480: "вторая реплика"})
    with TestClient(app) as client:
        with client.websocket_connect("/ws", headers=AUTH) as ws:
            session_id = open_session(client, ws)
            send_frames(ws, "remote", 0, 50, lambda seq: utterance_pcm(seq, 0))
            assert sync(ws)["ack_seq"] == {"remote": 49}
        session = app.state.sessions.get(session_id)
        wait_until(lambda: session.connection is None)
        assert app.state.sessions.get(session_id) is session  # осиротела, не удалена
        with client.websocket_connect("/ws", headers=AUTH) as ws2:
            ws2.send_json(
                resume_hello(
                    session_id, remote_seq=99, remote_time_us=99 * 20_000
                )
                | {"last_ack": {"remote": 30}}
            )
            ack = ws2.receive_json()
            assert ack["type"] == "hello_ack" and ack["session_id"] == session_id
            assert "resume" in ack["features"]
            assert ack["ack_seq"] == {"remote": 49} and ack["server_time_us"] > 0
            assert ws2.receive_json()["type"] == "asr_status"
            # Клиент досылает с запасом: 40–49 уже приняты (дубликаты), 50–99 новые,
            # затем живой поток со второй репликой.
            send_frames(ws2, "remote", 40, 100, lambda seq: utterance_pcm(seq, 0))
            send_frames(ws2, "remote", 100, 200, lambda seq: utterance_pcm(seq, 100, LOUDER))
            messages: list[dict] = []
            finals = []
            while len(finals) < 2:
                message = ws2.receive_json()
                messages.append(message)
                if message["type"] == "transcript_final":
                    finals.append(message)
            assert [m["text"] for m in finals] == ["первая реплика", "вторая реплика"]
            assert finals[0]["t_end"] <= finals[1]["t_start"]
            assert not [m for m in messages if m["type"] in ("error", "gap")]
            assert sync(ws2)["ack_seq"] == {"remote": 199}
            assert session.sequences.duplicates == 10
            assert [item.text for item in session.context.items] == [
                "первая реплика",
                "вторая реплика",
            ]
            ws2.send_json({"type": "stop", "session_id": session_id})


def test_resume_gap_sends_gap_event_and_context_mark_and_advances_ack():
    # Задача 11.2.3: клиент не смог дослать (буфер истёк) — дыра между последним
    # принятым и первым досланным кадром: gap, отметка в контексте, без audio_gap;
    # речь до дыры финализируется отдельно; ACK продолжается с первого досланного.
    app = make_app(texts={16384: "фраза до обрыва", 20480: "фраза после"})
    with TestClient(app) as client:
        with client.websocket_connect("/ws", headers=AUTH) as ws:
            session_id = open_session(client, ws)
            send_frames(ws, "remote", 0, 50, lambda seq: utterance_pcm(seq, 0))
            sync(ws)
        session = app.state.sessions.get(session_id)
        wait_until(lambda: session.connection is None)
        with client.websocket_connect("/ws", headers=AUTH) as ws2:
            ws2.send_json(resume_hello(session_id, remote_seq=2000, remote_time_us=2000 * 20_000))
            assert ws2.receive_json()["ack_seq"] == {"remote": 49}
            ws2.receive_json()  # asr_status
            # Буфер клиента хранит только кадры с 1600 (≈ 31 с пропуска).
            send_frames(ws2, "remote", 1600, 1640, lambda seq: utterance_pcm(seq, 1600, LOUDER))
            send_frames(ws2, "remote", 1640, 1700, lambda seq: SILENT)
            messages: list[dict] = []
            gap = read_until(ws2, "gap", messages)
            assert gap == {
                "type": "gap",
                "session_id": session_id,
                "source": "remote",
                "t_start": 50 * 20_000,
                "t_end": 1600 * 20_000,
                "reason": "buffer_expired",
            }
            finals = []
            while len(finals) < 2:
                message = ws2.receive_json()
                messages.append(message)
                if message["type"] == "transcript_final":
                    finals.append(message)
            assert [m["text"] for m in finals] == ["фраза до обрыва", "фраза после"]
            assert finals[0]["t_end"] < gap["t_end"] <= finals[1]["t_start"]
            assert not [m for m in messages if m["type"] == "error"]
            assert sync(ws2)["ack_seq"] == {"remote": 1699}
            marks = [item for item in session.context.items if item.source == "gap"]
            assert [(m.text, m.t_start, m.t_end) for m in marks] == [
                ("[пропуск 31 с]", 50 * 20_000, 1600 * 20_000)
            ]
            # Отметка лежит между репликами по времени.
            assert [item.source for item in session.context.items] == ["remote", "gap", "remote"]


def test_resume_without_gap_when_client_resends_contiguously():
    # Досылка без дыры: gap не отправляется, отметок в контексте нет.
    app = make_app()
    with TestClient(app) as client:
        with client.websocket_connect("/ws", headers=AUTH) as ws:
            session_id = open_session(client, ws)
            send_frames(ws, "mic", 0, 10, lambda seq: SILENT)
            sync(ws)
        session = app.state.sessions.get(session_id)
        wait_until(lambda: session.connection is None)
        with client.websocket_connect("/ws", headers=AUTH) as ws2:
            ws2.send_json(resume_hello(session_id, mic_seq=20, mic_time_us=20 * 20_000))
            assert ws2.receive_json()["ack_seq"] == {"mic": 9}
            ws2.receive_json()
            send_frames(ws2, "mic", 10, 21, lambda seq: SILENT)
            assert sync(ws2)["ack_seq"] == {"mic": 20}
            assert not [i for i in session.context.items if i.source == "gap"]


def test_orphan_ttl_expiry_cleans_session_and_hello_gets_4404():
    # Задача 11.2.1, 2.6: по истечении TTL — полная очистка; hello с этим session_id
    # и с неизвестным — закрытие 4404; после stop возобновить тоже нельзя.
    app = make_app(ttl=0.2)
    with TestClient(app) as client:
        with client.websocket_connect("/ws", headers=AUTH) as ws:
            session_id = open_session(client, ws)
            send_frames(ws, "remote", 0, 5, lambda seq: LOUD)
            sync(ws)
        session = app.state.sessions.get(session_id)
        assert session is not None
        wait_until(lambda: len(app.state.sessions) == 0)
        assert session.closed
        assert session.context.items == () and not session.sequences.last
        for unknown in (session_id, "s_never_existed"):
            with client.websocket_connect("/ws", headers=AUTH) as ws2:
                ws2.send_json(resume_hello(unknown, remote_seq=4, remote_time_us=80_000))
                with pytest.raises(WebSocketDisconnect) as closed:
                    ws2.receive_json()
                assert closed.value.code == 4404
        # Новое соединение с обычным hello создаёт новую сессию (клиент начинает заново).
        with client.websocket_connect("/ws", headers=AUTH) as ws3:
            new_id = open_session(client, ws3)
            assert new_id != session_id
            ws3.send_json({"type": "stop", "session_id": new_id})
            with pytest.raises(WebSocketDisconnect) as stopped:
                ws3.receive_json()
            assert stopped.value.code == 1000
        # После stop сессия очищена сразу: возобновление невозможно.
        with client.websocket_connect("/ws", headers=AUTH) as ws4:
            ws4.send_json(resume_hello(new_id))
            with pytest.raises(WebSocketDisconnect) as after_stop:
                ws4.receive_json()
            assert after_stop.value.code == 4404


def test_resume_within_ttl_keeps_session_alive_past_original_ttl():
    # Возобновление снимает таймер очистки: сессия живёт дольше исходного TTL.
    app = make_app(ttl=0.6)
    with TestClient(app) as client:
        with client.websocket_connect("/ws", headers=AUTH) as ws:
            session_id = open_session(client, ws)
            sync(ws)
        session = app.state.sessions.get(session_id)
        wait_until(lambda: session.connection is None)
        with client.websocket_connect("/ws", headers=AUTH) as ws2:
            ws2.send_json(resume_hello(session_id))
            assert ws2.receive_json()["session_id"] == session_id
            ws2.receive_json()
            time.sleep(1.0)
            assert not session.closed and app.state.sessions.get(session_id) is session
            assert sync(ws2)["type"] == "pong"


def seed_question(app, session_id: str) -> None:
    session = app.state.sessions.get(session_id)
    session.context.add(FinalUtterance("u_remote_00000001", "remote", "Когда будет готово?", 0, 2_000_000))


def test_answer_finished_while_orphaned_is_replayed_without_deltas():
    # Задача 11.2.4: генерация, начатая до разрыва, завершается без клиента; после
    # возобновления сервер повторяет терминальное событие, дельты не повторяются.
    app = make_app(answer_client=SlowAnswerClient(delay=0.4))
    with TestClient(app) as client:
        with client.websocket_connect("/ws", headers=AUTH) as ws:
            session_id = open_session(client, ws)
            seed_question(app, session_id)
            ws.send_json({"type": "request_answer", "session_id": session_id, "request_id": "r_1"})
            seen: list[dict] = []
            read_until(ws, "answer_delta", seen)  # ответ начался, но не завершён
        session = app.state.sessions.get(session_id)
        wait_until(lambda: session.connection is None)
        # Ответ завершается, пока клиента нет.
        wait_until(lambda: session.answers.requests["r_1"].terminal is not None)
        with client.websocket_connect("/ws", headers=AUTH) as ws2:
            ws2.send_json(resume_hello(session_id))
            replay: list[dict] = []
            done = read_until(ws2, "answer_done", replay)
            assert done["request_id"] == "r_1" and done["short"] == "Ответ готов."
            assert [m["type"] for m in replay] == ["hello_ack", "asr_status", "answer_done"]
            assert not [m for m in replay if m["type"] == "answer_delta"]


def test_terminal_sent_just_before_break_is_replayed_and_old_ones_are_not():
    # Задача 11.2.4: клиент мог не получить терминал, отправленный перед обрывом, —
    # повтор; ответ, завершённый задолго до обрыва, не повторяется.
    app = make_app(answer_client=SlowAnswerClient(delay=0.0))
    with TestClient(app) as client:
        with client.websocket_connect("/ws", headers=AUTH) as ws:
            session_id = open_session(client, ws)
            seed_question(app, session_id)
            ws.send_json({"type": "request_answer", "session_id": session_id, "request_id": "r_1"})
            read_until(ws, "answer_done", [])
        session = app.state.sessions.get(session_id)
        wait_until(lambda: session.connection is None)
        with client.websocket_connect("/ws", headers=AUTH) as ws2:
            ws2.send_json(resume_hello(session_id))
            replay: list[dict] = []
            read_until(ws2, "answer_done", replay)
            assert replay[-1]["request_id"] == "r_1"
        # Устаревший терминал (раньше окна повтора) не повторяется.
        wait_until(lambda: session.connection is None)
        session.answers.requests["r_1"].terminal_at -= 1000
        with client.websocket_connect("/ws", headers=AUTH) as ws3:
            ws3.send_json(resume_hello(session_id))
            ws3.receive_json()  # hello_ack
            ws3.receive_json()  # asr_status
            after: list[dict] = []
            sync(ws3, after)
            assert [m["type"] for m in after] == ["pong"]  # повтора answer_done нет


def test_new_connection_displaces_old_one_that_is_not_yet_detected_as_dead():
    # Клиент переподключился раньше, чем сервер заметил обрыв: старое подключение
    # закрывается (4000), сессия переходит к новому и не удаляется.
    app = make_app()
    with TestClient(app) as client:
        with client.websocket_connect("/ws", headers=AUTH) as ws:
            session_id = open_session(client, ws)
            session = app.state.sessions.get(session_id)
            with client.websocket_connect("/ws", headers=AUTH) as ws2:
                ws2.send_json(resume_hello(session_id))
                assert ws2.receive_json()["session_id"] == session_id
                ws2.receive_json()
                with pytest.raises(WebSocketDisconnect) as old:
                    ws.receive_json()
                assert old.value.code == 4000
                time.sleep(0.1)
                assert not session.closed and app.state.sessions.get(session_id) is session
                assert sync(ws2)["type"] == "pong"


def test_pong_reports_ack_seq_per_channel():
    # Задача 11.2.5: pong содержит ack_seq (последний непрерывно принятый seq каждого канала).
    app = make_app()
    with TestClient(app) as client:
        with client.websocket_connect("/ws", headers=AUTH) as ws:
            open_session(client, ws)
            assert "ack_seq" not in sync(ws)
            send_frames(ws, "mic", 0, 3, lambda seq: SILENT)
            send_frames(ws, "remote", 0, 7, lambda seq: SILENT)
            assert sync(ws)["ack_seq"] == {"mic": 2, "remote": 6}


@pytest.mark.asyncio
async def test_orphan_session_ignores_events_and_broken_connection_does_not_crash():
    # Фоновые задачи сессии не падают при обрыве: отправка в оборванное подключение
    # и в осиротевшую сессию — тихо ничего не делает; восстановление — новый attach.
    delivered: list[dict] = []
    fail = {"on": False}

    async def send(message: dict) -> None:
        if fail["on"]:
            raise RuntimeError("сокет закрыт")
        delivered.append(message)

    service = AsrService(FakeAsrClient(), health_interval_s=3600)
    service.status = "ready"
    session = Session(settings(), service, send, ContentVad)
    await session.send({"type": "asr_status"})
    fail["on"] = True
    await session.send({"type": "asr_status"})  # не бросает
    assert session.connection.broken
    fail["on"] = False
    await session.send({"type": "asr_status"})
    assert len(delivered) == 1  # сломанное подключение больше не используется
    connection = session.connection
    assert session.detach(connection) and session.connection is None
    await session.send({"type": "asr_status"})
    assert len(delivered) == 1
    assert not session.detach(connection)  # повторный detach — нет-операция
    new_messages: list[dict] = []

    async def send_new(message: dict) -> None:
        new_messages.append(message)

    assert session.attach(Connection(send_new)) is None
    await session.send({"type": "asr_status"})
    assert len(new_messages) == 1
    await session.asr.close()
    await session.close()


@pytest.mark.asyncio
async def test_registry_ttl_expiry_disposes_once_and_adopt_cancels_timer():
    # Реестр: осиротевшая сессия очищается ровно один раз после TTL; adopt снимает таймер.
    disposed: list[str] = []

    async def dispose(session) -> None:
        disposed.append(session.session_id)
        await session.close()

    service = AsrService(FakeAsrClient(), health_interval_s=3600)
    service.status = "ready"

    async def noop(message: dict) -> None:
        pass

    registry = SessionRegistry(0.1, dispose)
    kept = Session(settings(), service, noop, ContentVad)
    expired = Session(settings(), service, noop, ContentVad)
    registry.add(kept)
    registry.add(expired)
    registry.orphan(kept)
    registry.orphan(expired)
    registry.adopt(kept)
    await asyncio.sleep(0.3)
    assert disposed == [expired.session_id]
    assert registry.get(expired.session_id) is None and registry.get(kept.session_id) is kept
    await registry.close_all()
    assert set(disposed) == {expired.session_id, kept.session_id} and len(registry) == 0
    await service.close()


async def hotkey_group_text(items: list[FinalUtterance]) -> str:
    context = SessionContext()
    for item in items:
        context.add(item)
    stream = FakeStream([["Ответ."]])

    async def send(message: dict) -> None:
        pass

    answers = AnswerManager("s_A", context, stream, send)
    await answers.handle(
        RequestAnswer.model_validate(
            {"type": "request_answer", "session_id": "s_A", "request_id": "r_1"}
        )
    )
    await answers.active.task
    return stream.calls[0][1].text


@pytest.mark.asyncio
async def test_gap_longer_than_4s_closes_current_question_shorter_does_not():
    # Задача 11.2.3: пропуск > 4 с закрывает текущий вопрос (вопрос до пропуска не
    # склеивается с репликой после него); пропуск ≤ 4 с вопрос не закрывает.
    def items(gap_seconds: int) -> list[FinalUtterance]:
        gap_end = 2_000_000 + gap_seconds * 1_000_000
        return [
            FinalUtterance("u_remote_1", "remote", "Мы подготовили отчёт", 0, 2_000_000),
            FinalUtterance("gap_1", "gap", f"[пропуск {gap_seconds} с]", 2_000_000, gap_end),
            FinalUtterance("u_remote_2", "remote", "и отправили заказчику", gap_end, gap_end + 2_000_000),
        ]

    assert await hotkey_group_text(items(7)) == "и отправили заказчику"
    assert await hotkey_group_text(items(4)) == "Мы подготовили отчёт и отправили заказчику"
    assert await hotkey_group_text(items(3)) == "Мы подготовили отчёт и отправили заказчику"


@pytest.mark.asyncio
async def test_backlog_finals_of_two_channels_are_ordered_by_time_in_context():
    # Задача 11.2.2 «восстанавливает порядок»: при досылке финал remote (приоритет в
    # очереди ASR) может завершиться раньше более ранней реплики mic; в контексте и
    # подсказке реплики лежат по времени начала.
    session, _messages, asr = make_long_session(FakeAnswerClient())
    await feed(session, asr, 1, "remote", "позже по времени", 50_000_000)
    await feed(session, asr, 2, "mic", "раньше по времени", 40_000_000)
    assert [item.text for item in session.context.items] == [
        "раньше по времени",
        "позже по времени",
    ]
    await close_all(session)


def test_final_prepared_while_client_absent_is_replayed_once_before_answer_terminals():
    # Задача 11.2 (решение координатора): transcript_final, подготовленный при
    # отсутствии клиента, приходит после возобновления один раз (после asr_status,
    # до терминалов ответов), без дублей; повторный разрыв его не возвращает.
    app = make_app(
        texts={16384: "реплика во время обрыва"},
        asr_delay=0.5,
        answer_client=SlowAnswerClient(delay=0.0),
    )
    with TestClient(app) as client:
        with client.websocket_connect("/ws", headers=AUTH) as ws:
            session_id = open_session(client, ws)
            seed_question(app, session_id)
            ws.send_json({"type": "request_answer", "session_id": session_id, "request_id": "r_1"})
            read_until(ws, "answer_done", [])
            send_frames(ws, "remote", 0, 100, lambda seq: utterance_pcm(seq, 0))
            sync(ws)  # все кадры приняты, финал ушёл в (медленный) ASR
        session = app.state.sessions.get(session_id)
        wait_until(lambda: session.connection is None)
        # Финал готовится, пока клиента нет.
        wait_until(lambda: len(session._recent_finals) == 1 and not session._recent_finals[0][2])
        with client.websocket_connect("/ws", headers=AUTH) as ws2:
            ws2.send_json(resume_hello(session_id, remote_seq=99, remote_time_us=99 * 20_000))
            replay: list[dict] = []
            sync(ws2, replay)
            types = [m["type"] for m in replay]
            assert types[:3] == ["hello_ack", "asr_status", "transcript_final"]
            finals = [m for m in replay if m["type"] == "transcript_final"]
            assert len(finals) == 1
            assert finals[0]["text"] == "реплика во время обрыва"
            assert finals[0]["utterance_id"].startswith("u_remote_")
            # Терминалы ответов идут после повтора транскрипта.
            assert types.index("transcript_final") < types.index("answer_done")
        # Финал старше окна повтора и доставленный уже не повторяется.
        wait_until(lambda: session.connection is None)
        session._recent_finals = type(session._recent_finals)(
            ((moment - 1000, message, True) for moment, message, _ in session._recent_finals),
            maxlen=session._recent_finals.maxlen,
        )
        with client.websocket_connect("/ws", headers=AUTH) as ws3:
            ws3.send_json(resume_hello(session_id))
            again: list[dict] = []
            sync(ws3, again)
            assert not [m for m in again if m["type"] == "transcript_final"]


def test_final_sent_over_silently_dead_connection_is_replayed_once_on_takeover():
    # Тихий обрыв: сервер не заметил разрыв, финал ушёл в «живое» старое подключение
    # без ошибки. Возобновление с вытеснением повторяет его на новое подключение один
    # раз (клиент отсекает по utterance_id); без дублей внутри одного возобновления.
    app = make_app(texts={16384: "реплика в мёртвый сокет"})
    with TestClient(app) as client:
        with client.websocket_connect("/ws", headers=AUTH) as ws:
            session_id = open_session(client, ws)
            send_frames(ws, "remote", 0, 100, lambda seq: utterance_pcm(seq, 0))
            session = app.state.sessions.get(session_id)
            # Сервер отправил финал по старому подключению (ошибки сокета нет).
            wait_until(lambda: len(session._recent_finals) == 1)
            assert session._recent_finals[0][2] is True and session.connection is not None
            with client.websocket_connect("/ws", headers=AUTH) as ws2:
                ws2.send_json(resume_hello(session_id, remote_seq=99, remote_time_us=99 * 20_000))
                replay: list[dict] = []
                sync(ws2, replay)
                finals = [m for m in replay if m["type"] == "transcript_final"]
                assert [m["text"] for m in finals] == ["реплика в мёртвый сокет"]
                types = [m["type"] for m in replay]
                assert types[:3] == ["hello_ack", "asr_status", "transcript_final"]
                with pytest.raises(WebSocketDisconnect) as old:
                    # Старый сокет вытеснен; его накопленные сообщения вычитываем до закрытия.
                    while True:
                        ws.receive_json()
                assert old.value.code == 4000
