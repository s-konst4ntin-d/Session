"""Реестр живых и осиротевших сессий (задача 11): возобновление после обрыва WS."""

from __future__ import annotations

import asyncio
import logging
from collections.abc import Awaitable, Callable

from .session import Session

logger = logging.getLogger(__name__)


class SessionRegistry:
    """Сессии по session_id. Осиротевшая (без WebSocket) живёт ttl_s, затем очищается."""

    def __init__(self, ttl_s: float, dispose: Callable[[Session], Awaitable[None]]) -> None:
        self.ttl_s = ttl_s
        self._dispose = dispose
        self._sessions: dict[str, Session] = {}
        self._timers: dict[str, asyncio.Task] = {}

    def __len__(self) -> int:
        return len(self._sessions)

    def add(self, session: Session) -> None:
        self._sessions[session.session_id] = session

    def get(self, session_id: str) -> Session | None:
        session = self._sessions.get(session_id)
        if session is not None and session.closed:
            return None
        return session

    def orphan(self, session: Session) -> None:
        """Подключение потеряно: сессия ждёт возобновления ttl_s секунд."""
        if self._sessions.get(session.session_id) is not session:
            return
        self._cancel_timer(session.session_id)
        self._timers[session.session_id] = asyncio.create_task(
            self._expire(session), name=f"orphan-ttl-{session.session_id}"
        )
        logger.info("Сессия осиротела, ждёт возобновления: id=%s ttl_с=%.0f", session.session_id, self.ttl_s)

    def adopt(self, session: Session) -> None:
        """Сессия возобновлена: таймер очистки снимается."""
        self._cancel_timer(session.session_id)

    async def _expire(self, session: Session) -> None:
        await asyncio.sleep(self.ttl_s)
        if self._sessions.get(session.session_id) is not session:
            return
        # Сначала убрать из реестра: hello с этим session_id уже получит 4404.
        self._sessions.pop(session.session_id, None)
        self._timers.pop(session.session_id, None)
        logger.info("TTL осиротевшей сессии истёк, состояние удаляется: id=%s", session.session_id)
        await self._dispose(session)

    def _cancel_timer(self, session_id: str) -> None:
        timer = self._timers.pop(session_id, None)
        if timer is not None and timer is not asyncio.current_task() and not timer.done():
            timer.cancel()

    async def remove(self, session: Session) -> None:
        """Нормальное завершение (stop, ошибка): полная очистка сразу."""
        self._cancel_timer(session.session_id)
        if self._sessions.get(session.session_id) is session:
            self._sessions.pop(session.session_id, None)
        await self._dispose(session)

    async def close_all(self) -> None:
        """Остановка приложения: все сессии очищаются."""
        for timer in self._timers.values():
            if not timer.done():
                timer.cancel()
        sessions = list(self._sessions.values())
        self._timers.clear()
        self._sessions.clear()
        for session in sessions:
            await self._dispose(session)
