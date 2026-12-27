"""Строгий потоковый разбор внутреннего заголовка AUTO/1 (протокол §7)."""

from __future__ import annotations

import json
from dataclasses import dataclass

_PREFIX = "AUTO/1 "
_FIELDS = ["needs_answer", "needs_search", "search_query"]
_EXACT_REFUSAL = 'AUTO/1 {"needs_answer":false,"needs_search":false,"search_query":""}'


class AutoFormatInvalid(Exception):
    """Формат нельзя исправлять по смыслу или показывать как ответ."""


@dataclass(frozen=True, slots=True)
class AutoHeader:
    needs_answer: bool
    needs_search: bool
    search_query: str


def _object_pairs(pairs: list[tuple[str, object]]) -> dict:
    if [key for key, _ in pairs] != _FIELDS:
        raise AutoFormatInvalid
    return dict(pairs)


def _has_format_whitespace(value: str) -> bool:
    quoted = False
    escaped = False
    for char in value:
        if quoted:
            if escaped:
                escaped = False
            elif char == "\\":
                escaped = True
            elif char == '"':
                quoted = False
        elif char == '"':
            quoted = True
        elif char.isspace():
            return True
    return False


def parse_header_line(line: str) -> AutoHeader:
    """Компактный JSON, точный порядок полей и семантические ограничения."""
    if line.endswith("\r"):
        line = line[:-1]
    if not line.startswith(_PREFIX):
        raise AutoFormatInvalid
    raw = line[len(_PREFIX) :]
    if _has_format_whitespace(raw):
        raise AutoFormatInvalid
    try:
        data = json.loads(raw, object_pairs_hook=_object_pairs)
    except (json.JSONDecodeError, TypeError, ValueError) as exc:
        raise AutoFormatInvalid from exc
    if not isinstance(data, dict) or list(data) != _FIELDS:
        raise AutoFormatInvalid
    needs_answer = data["needs_answer"]
    needs_search = data["needs_search"]
    query = data["search_query"]
    if type(needs_answer) is not bool or type(needs_search) is not bool:
        raise AutoFormatInvalid
    if not isinstance(query, str) or len(query) > 500 or "\n" in query or "\r" in query:
        raise AutoFormatInvalid
    if not needs_answer and (needs_search or query):
        raise AutoFormatInvalid
    if needs_search and (not needs_answer or not query.strip()):
        raise AutoFormatInvalid
    if not needs_search and query:
        raise AutoFormatInvalid
    return AutoHeader(needs_answer, needs_search, query.strip())


class AutoHeaderParser:
    """Служебный префикс накапливается отдельно; тело выдаётся только после LF."""

    def __init__(self) -> None:
        self.buffer = ""
        self.header: AutoHeader | None = None
        self.body_started = False

    def feed(self, piece: str) -> tuple[AutoHeader | None, str]:
        if self.header is not None:
            return None, self._body(piece)
        self.buffer += piece
        if not _PREFIX.startswith(self.buffer) and not self.buffer.startswith(_PREFIX):
            raise AutoFormatInvalid
        if "\n" not in self.buffer:
            if len(self.buffer.encode("utf-8")) > 1024:
                raise AutoFormatInvalid
            return None, ""
        if len(self.buffer.encode("utf-8")) > 1024:
            # 1024 байта — предел служебной строки, а не всего ответа.
            header_bytes = len(self.buffer.split("\n", 1)[0].encode("utf-8")) + 1
            if header_bytes > 1024:
                raise AutoFormatInvalid
        line, body = self.buffer.split("\n", 1)
        self.buffer = ""
        self.header = parse_header_line(line)
        return self.header, self._body(body)

    def _body(self, piece: str) -> str:
        if not self.body_started:
            piece = piece.lstrip(" \t\r\n")
            if piece:
                self.body_started = True
        return piece

    def finish(self) -> AutoHeader:
        if self.header is not None:
            return self.header
        # Единственный запасной разбор без LF: точный текст отказа целиком.
        if self.buffer == _EXACT_REFUSAL:
            self.header = AutoHeader(False, False, "")
            return self.header
        raise AutoFormatInvalid
