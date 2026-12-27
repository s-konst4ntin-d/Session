"""Журнал сервера: логгеры session_server.* на INFO в stdout (задача 09b).

uvicorn настраивает только свои логгеры, поэтому без этого модуля метрики
сервера теряются. В журнал не пишутся текст разговора, подсказки, запросы
поиска (только длина) и ключи.
"""

from __future__ import annotations

import logging
import sys

LOG_FORMAT = "%(asctime)s %(levelname)s %(name)s: %(message)s"
_HANDLER_MARK = "_session_server_stdout"


def configure_logging(level: int = logging.INFO) -> None:
    """Идемпотентно: повторный вызов не добавляет второй обработчик."""
    root = logging.getLogger("session_server")
    root.setLevel(level)
    for handler in root.handlers:
        if getattr(handler, _HANDLER_MARK, False):
            return
    handler = logging.StreamHandler(sys.stdout)
    handler.setFormatter(logging.Formatter(LOG_FORMAT))
    setattr(handler, _HANDLER_MARK, True)
    root.addHandler(handler)
