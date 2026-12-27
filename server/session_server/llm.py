"""Потоковый OpenAI-совместимый клиент Kimi: hotkey, AUTO/1 и подробности."""

from __future__ import annotations

import asyncio
import json
import logging
import re
from collections.abc import AsyncIterator, Callable
from contextlib import aclosing
from dataclasses import dataclass
from pathlib import Path
from typing import Protocol

import httpx
from pydantic import SecretStr

from .context import FinalUtterance, format_line
from .settings import Settings

logger = logging.getLogger(__name__)

AUTO_REMINDER = (
    '\n\nОтвет начни с первого байта в таком формате; значения выбери по вопросу '
    '(для фактического вопроса — с поиском, для бытового — без):\n'
    'AUTO/1 {"needs_answer":true,"needs_search":false,"search_query":""}\n'
    'AUTO/1 {"needs_answer":true,"needs_search":true,"search_query":"срок хранения первичных бухгалтерских документов"}\n'
    'Затем один LF и краткий ответ; для отказа needs_answer=false, тела нет.'
)
DETAILS_HEADER_RE = re.compile(r"^DETAILS/1 \{\"corrected\":(true|false)\}\r?\n")


PRIMARY = "основная"
FALLBACK = "запасная"
# Заголовок без LF дольше этого — не заголовок: поток всё равно считается ответившим.
HEADER_READY_MAX_CHARS = 256


def _visible_text_ready(text: str) -> bool:
    """Краткий ответ: пришёл первый непробельный символ."""
    return bool(text.strip())


def _header_ready(text: str) -> bool:
    """AUTO/1 и DETAILS/1: заголовок завершён LF (или явно слишком длинный)."""
    return "\n" in text or len(text) > HEADER_READY_MAX_CHARS


class LlmError(Exception):
    code = "llm_unavailable"
    message = "Модель ответа недоступна"
    # Задача 15: сбой шлюза, который имеет смысл один раз повторить сразу
    # (HTTP 5xx и 400 «text content is empty»).
    transient = False
    status: int | None = None

    def __init__(self, *args, status: int | None = None, transient: bool = False) -> None:
        super().__init__(*args)
        self.status = status
        self.transient = transient


class LlmTimeout(LlmError):
    code = "llm_timeout"
    message = "Модель не ответила вовремя"


class LlmEmpty(LlmError):
    code = "llm_empty"
    message = "Модель вернула пустой ответ"


def summary_block(summary: str) -> str:
    """Блок резюме перед расшифровкой (задача 11); пустое резюме — без блока."""
    return f"Кратко о ранее сказанном: {summary}\n\n" if summary else ""


class ShortAnswerClient(Protocol):
    # summary передаётся только непустым (см. AnswerManager._summary_kwargs).
    def stream(
        self,
        context: tuple[FinalUtterance, ...],
        utterance: FinalUtterance,
        summary: str = "",
    ) -> AsyncIterator[str]: ...


@dataclass(frozen=True, slots=True)
class DetailsChunk:
    corrected: bool | None
    text: str = ""


class AnswerClient(ShortAnswerClient, Protocol):
    def stream_auto(
        self,
        context: tuple[FinalUtterance, ...],
        utterance: FinalUtterance,
        summary: str = "",
    ) -> AsyncIterator[str]: ...

    def stream_details(
        self,
        context: tuple[FinalUtterance, ...],
        utterance: FinalUtterance,
        short: str,
        sources: list[dict],
        summary: str = "",
    ) -> AsyncIterator[str]: ...


class KimiClient:
    """Один hotkey-вызов без AUTO/1; повтор разрешён только для пустого ответа."""

    def __init__(
        self,
        settings: Settings,
        *,
        http_client: httpx.AsyncClient | None = None,
    ) -> None:
        self.settings = settings
        # Метрики задачи 19.2: кто ответил и сколько раз запускалась запасная.
        self.provider_wins_total = {PRIMARY: 0, FALLBACK: 0}
        self.fallback_started_total = 0
        self._owns_http = http_client is None
        self._http = http_client or httpx.AsyncClient(
            timeout=httpx.Timeout(
                settings.ai_read_timeout_s,
                connect=settings.ai_connect_timeout_s,
            )
        )
        self._system_prompt = (
            Path(__file__).resolve().parent / "prompts" / "answer_short.md"
        ).read_text(encoding="utf-8")
        self._auto_prompt = (
            Path(__file__).resolve().parent / "prompts" / "answer_auto.md"
        ).read_text(encoding="utf-8")
        self._details_prompt = (
            Path(__file__).resolve().parent / "prompts" / "answer_details.md"
        ).read_text(encoding="utf-8")
        self._summary_prompt = (
            Path(__file__).resolve().parent / "prompts" / "summary.md"
        ).read_text(encoding="utf-8")

    def _messages(
        self,
        context: tuple[FinalUtterance, ...],
        utterance: FinalUtterance,
        summary: str = "",
    ) -> list[dict[str, str]]:
        # Задача 06b: transcript и целевой вопрос — одно user-сообщение. Слова
        # пользователя никогда не становятся предыдущим ответом ассистента.
        # Задача 11: резюме более раннего разговора — блок перед расшифровкой.
        transcript = "\n".join(
            format_line(item) for item in sorted(context, key=lambda item: item.t_start)
        )
        content = summary_block(summary)
        content += "Расшифровка разговора (по времени):\n" + (transcript or "Реплик пока нет.")
        content += f"\n\nВопрос собеседника, на который нужно ответить: «{utterance.text}»"
        return [
            {"role": "system", "content": self._system_prompt},
            {"role": "user", "content": content},
        ]

    def _payload_for_messages(
        self,
        messages: list[dict[str, str]],
        *,
        model: str | None = None,
        extra_body: dict | None = None,
    ) -> dict:
        payload = {
            "model": model or self.settings.ai_model,
            "messages": messages,
            "max_tokens": self.settings.ai_max_tokens,
            "temperature": 0.3,
            "stream": True,
            "stream_options": {"include_usage": True},
        }
        # Дополнительные параметры (например, отключение рассуждений Qwen) не
        # могут подменить обязательные поля запроса.
        for key, value in (self.settings.ai_extra_body if extra_body is None else extra_body).items():
            payload.setdefault(key, value)
        return payload

    def _payload(
        self,
        context: tuple[FinalUtterance, ...],
        utterance: FinalUtterance,
        summary: str = "",
    ) -> dict:
        # Hotkey задачи 06: никакого AUTO/1 и служебной грамматики этапа 2.
        return self._payload_for_messages(self._messages(context, utterance, summary))

    async def stream(
        self,
        context: tuple[FinalUtterance, ...],
        utterance: FinalUtterance,
        summary: str = "",
    ) -> AsyncIterator[str]:
        # KimiClient используется AnswerManager, который повторяет только LlmEmpty.
        # Hotkey задачи 06: никакого AUTO/1; видимый токен — первый непробельный.
        messages = self._messages(context, utterance, summary)
        async with aclosing(
            self._stream_messages(
                messages,
                ready=_visible_text_ready,
                after_s=self.settings.ai_fallback_after_s,
            )
        ) as pieces:
            async for piece in pieces:
                yield piece

    def _stream_messages(
        self,
        messages: list[dict[str, str]],
        *,
        ready: Callable[[str], bool],
        after_s: float,
        details: bool = False,
    ) -> AsyncIterator[str]:
        """Поток основного провайдера; при включённой запасной модели — с hedged request.

        details=True: основной провайдер — провайдер подробностей (AI_DETAILS_*).
        """
        settings = self.settings
        if details:
            main_model, main_extra = settings.details_model, settings.details_extra_body
            main_base, main_key = settings.details_api_base, settings.details_api_key
        else:
            main_model, main_extra = settings.ai_model, settings.ai_extra_body
            main_base, main_key = settings.ai_api_base, settings.ai_api_key

        def open_primary() -> AsyncIterator[str]:
            payload = self._payload_for_messages(messages, model=main_model, extra_body=main_extra)
            if details:
                return self._stream_payload(payload, api_base=main_base, api_key=main_key)
            return self._stream_payload(payload)

        if not settings.fallback_enabled:
            return open_primary()

        def open_fallback() -> AsyncIterator[str]:
            payload = self._payload_for_messages(
                messages,
                model=settings.ai_fallback_model,
                extra_body=settings.ai_fallback_extra_body,
            )
            return self._stream_payload(
                payload,
                api_base=settings.fallback_api_base,
                api_key=settings.fallback_api_key,
            )

        return self._hedged(open_primary, open_fallback, after_s=after_s, ready=ready)

    async def _hedged(
        self,
        open_primary: Callable[[], AsyncIterator[str]],
        open_fallback: Callable[[], AsyncIterator[str]],
        *,
        after_s: float,
        ready: Callable[[str], bool],
    ) -> AsyncIterator[str]:
        """Hedged request (задача 19.2).

        Запрос уходит основной модели. Если за after_s не получен первый видимый токен
        (ready(накопленный_текст)) или основная завершилась ошибкой/пустым ответом,
        параллельно запускается тот же запрос к запасной. Дальше идёт поток, который
        первым дал видимый токен (или завершился непустым ответом); второй отменяется
        сразу: его HTTP-поток закрывается. Исключение, если не ответил никто, — ошибка
        основной. Отмена вызывающего закрывает оба потока. В журнал — только имена
        провайдеров и задержки, без текста.
        """
        loop = asyncio.get_running_loop()
        started = loop.time()
        queue: asyncio.Queue[tuple[str, str, object]] = asyncio.Queue()
        tasks: dict[str, asyncio.Task] = {}
        parts: dict[str, list[str]] = {}
        errors: dict[str, BaseException] = {}
        ended: set[str] = set()
        first_token_ms: dict[str, int] = {}

        async def pump(name: str, stream: AsyncIterator[str]) -> None:
            try:
                async for piece in stream:
                    queue.put_nowait((name, "piece", piece))
                queue.put_nowait((name, "end", None))
            except Exception as exc:  # CancelledError сюда не попадает
                queue.put_nowait((name, "error", exc))
            finally:
                await stream.aclose()

        def launch(name: str, opener: Callable[[], AsyncIterator[str]]) -> None:
            parts[name] = []
            tasks[name] = asyncio.create_task(pump(name, opener()), name=f"llm-{name}")

        def elapsed_ms() -> int:
            return round((loop.time() - started) * 1000)

        winner: str | None = None
        launch(PRIMARY, open_primary)
        try:
            while winner is None:
                timeout = None
                if FALLBACK not in tasks:
                    timeout = max(0.0, started + after_s - loop.time())
                try:
                    async with asyncio.timeout(timeout):
                        name, kind, payload = await queue.get()
                except TimeoutError:
                    logger.info(
                        "Запасная модель запущена: основная не дала видимого токена за %d мс",
                        elapsed_ms(),
                    )
                    self.fallback_started_total += 1
                    launch(FALLBACK, open_fallback)
                    continue
                if kind == "piece":
                    parts[name].append(payload)  # type: ignore[arg-type]
                    if ready("".join(parts[name])):
                        winner = name
                elif kind == "end":
                    ended.add(name)
                    if "".join(parts[name]).strip():
                        winner = name
                    else:
                        errors[name] = LlmEmpty()
                else:
                    errors[name] = payload  # type: ignore[assignment]
                if winner is not None:
                    first_token_ms[winner] = elapsed_ms()
                elif name == PRIMARY and name in errors and FALLBACK not in tasks:
                    logger.info(
                        "Запасная модель запущена: основная завершилась ошибкой класс=%s",
                        type(errors[name]).__name__,
                    )
                    self.fallback_started_total += 1
                    launch(FALLBACK, open_fallback)
                elif set(errors) >= set(tasks) and FALLBACK in tasks:
                    logger.warning("Основная и запасная модели не ответили")
                    raise errors[PRIMARY]
            self.provider_wins_total[winner] += 1
            logger.info(
                "Ответила модель: провайдер=%s первый_токен_мс: основная=%s запасная=%s",
                winner,
                first_token_ms.get(PRIMARY, "нет" if PRIMARY in tasks else "—"),
                first_token_ms.get(FALLBACK, "нет" if FALLBACK in tasks else "не запускалась"),
            )
            for name, task in tasks.items():
                if name != winner:
                    task.cancel()
            await asyncio.gather(
                *(task for name, task in tasks.items() if name != winner),
                return_exceptions=True,
            )
            for piece in parts[winner]:
                yield piece
            while winner not in ended:
                name, kind, payload = await queue.get()
                if name != winner:
                    continue
                if kind == "piece":
                    yield payload  # type: ignore[misc]
                elif kind == "end":
                    ended.add(name)
                else:
                    raise payload  # type: ignore[misc]
        finally:
            # Отмена/закрытие вызывающего: оба HTTP-потока закрываются.
            for task in tasks.values():
                task.cancel()
            await asyncio.gather(*tasks.values(), return_exceptions=True)

    async def _stream_payload(
        self,
        payload: dict,
        *,
        api_base: str | None = None,
        api_key: SecretStr | None | bool = False,
    ) -> AsyncIterator[str]:
        # Ключ необязателен: локальный сервер работает без авторизации. False —
        # «взять ключ основного провайдера»; None/пустой ключ — без заголовка.
        key = self.settings.ai_api_key if api_key is False else api_key
        secret = key.get_secret_value() if key is not None else ""
        headers = {"Authorization": f"Bearer {secret}"} if secret else {}
        url = f"{(api_base or self.settings.ai_api_base).rstrip('/')}/chat/completions"
        try:
            async with self._http.stream(
                "POST", url, json=payload, headers=headers
            ) as response:
                if response.status_code >= 400:
                    # Тело читается только для распознавания известного сбоя шлюза
                    # и не попадает ни в исключение, ни в журнал.
                    empty_content = False
                    if response.status_code == 400:
                        body = await response.aread()
                        empty_content = b"text content is empty" in body.lower()
                    raise LlmError(
                        f"HTTP {response.status_code}",
                        status=response.status_code,
                        transient=response.status_code >= 500 or empty_content,
                    )
                lines = response.aiter_lines()
                first_content = True
                while True:
                    timeout = (
                        self.settings.ai_first_token_timeout_s
                        if first_content
                        else self.settings.ai_read_timeout_s
                    )
                    # До первого content это TTFT timeout, после него — read timeout
                    # на ожидание следующей строки. yield/send — вне asyncio.timeout.
                    async with asyncio.timeout(timeout):
                        line = await anext(lines, None)
                    if line is None:
                        break
                    if not line.startswith("data:"):
                        continue
                    data = line[5:].strip()
                    if data == "[DONE]":
                        break
                    try:
                        body = json.loads(data)
                    except json.JSONDecodeError:
                        continue
                    choices = body.get("choices")
                    if not isinstance(choices, list) or not choices:
                        continue
                    delta = choices[0].get("delta") or {}
                    # reasoning_content намеренно игнорируется: на WS уходит только content.
                    piece = delta.get("content")
                    if isinstance(piece, str) and piece:
                        first_content = False
                        yield piece
        except TimeoutError as exc:
            raise LlmTimeout from exc
        except httpx.TimeoutException as exc:
            raise LlmTimeout from exc
        except httpx.HTTPError as exc:
            # Тело ответа и URL с параметрами не попадают в исключение/логи.
            raise LlmError(type(exc).__name__) from exc
        except (TypeError, ValueError, AttributeError) as exc:
            raise LlmError("некорректный ответ модели") from exc

    async def stream_auto(
        self,
        context: tuple[FinalUtterance, ...],
        utterance: FinalUtterance,
        summary: str = "",
    ) -> AsyncIterator[str]:
        """Та же user-подсказка 06b плюс AUTO/1 и напоминание после реплики."""
        messages = self.auto_messages(context, utterance, summary)
        # Видимый «токен» автоответа — конец заголовка AUTO/1.
        async with aclosing(
            self._stream_messages(
                messages,
                ready=_header_ready,
                after_s=self.settings.ai_fallback_after_s,
            )
        ) as pieces:
            async for piece in pieces:
                yield piece

    def short_messages(
        self,
        context: tuple[FinalUtterance, ...],
        utterance: FinalUtterance,
        summary: str = "",
    ) -> list[dict[str, str]]:
        """Сообщения краткого ответа (hotkey); их же использует bench/model_bakeoff.py."""
        return self._messages(context, utterance, summary)

    def auto_messages(
        self,
        context: tuple[FinalUtterance, ...],
        utterance: FinalUtterance,
        summary: str = "",
    ) -> list[dict[str, str]]:
        """Сообщения автоответа AUTO/1; их же использует bench/model_bakeoff.py."""
        messages = self._messages(context, utterance, summary)
        messages[0] = {"role": "system", "content": self._auto_prompt}
        messages[-1]["content"] += AUTO_REMINDER
        return messages

    async def stream_details(
        self,
        context: tuple[FinalUtterance, ...],
        utterance: FinalUtterance,
        short: str,
        sources: list[dict],
        summary: str = "",
    ) -> AsyncIterator[str]:
        """Подробности и corrected получаются из одного отдельного вызова."""
        source_lines = []
        for index, source in enumerate(sources, 1):
            source_lines.append(
                f"Источник {index}: {source['title']}\nURL: {source['url']}\n"
                f"Сниппет: {source.get('snippet', '')}\n"
                f"Выдержка страницы: {source.get('text', '')}"
            )
        content = (
            summary_block(summary)
            + f"Целевой вопрос собеседника: «{utterance.text}»\n"
            f"Краткий ответ: «{short}»\n\n"
            + ("\n\n".join(source_lines) if source_lines else "Источники и выдержки отсутствуют.")
        )
        messages = [
            {"role": "system", "content": self._details_prompt},
            {"role": "user", "content": content},
        ]
        buffer = ""
        corrected: bool | None = None
        body_started = False
        # Порог запасной модели для подробностей свой; видимое — конец заголовка DETAILS/1.
        async for piece in self._stream_messages(
            messages,
            ready=_header_ready,
            after_s=self.settings.ai_details_fallback_after_s,
            details=True,
        ):
            if corrected is not None:
                if not body_started:
                    piece = piece.lstrip(" \t\r\n")
                    if piece:
                        body_started = True
                if piece:
                    yield DetailsChunk(None, piece)
                continue
            buffer += piece
            if len(buffer.encode("utf-8")) > 128 and "\n" not in buffer:
                raise LlmError("некорректный заголовок подробностей")
            if "\n" not in buffer:
                continue
            match = DETAILS_HEADER_RE.match(buffer)
            if match is None:
                raise LlmError("некорректный заголовок подробностей")
            corrected = match.group(1) == "true"
            yield DetailsChunk(corrected)
            remainder = buffer[match.end() :].lstrip(" \t\r\n")
            buffer = ""
            if remainder:
                body_started = True
                yield DetailsChunk(None, remainder)
        if corrected is None:
            raise LlmError("некорректный заголовок подробностей")

    async def summarize(self, previous: str, evicted: str, max_chars: int) -> str:
        """Новое резюме разговора = прошлое резюме + вытесненные реплики (задача 11).

        Модель, запасная модель и порог — как у подробностей (AI_DETAILS_*,
        AI_DETAILS_FALLBACK_AFTER_S); рассуждения отключаются теми же extra_body.
        Текст резюме и реплик в журнал не попадает.
        """
        content = (
            f"Прошлое резюме:\n{previous or 'Резюме пока нет.'}\n\n"
            f"Новые реплики (по времени):\n{evicted}\n\n"
            f"Составь новое резюме не длиннее {max_chars} символов."
        )
        messages = [
            {"role": "system", "content": self._summary_prompt},
            {"role": "user", "content": content},
        ]
        pieces: list[str] = []
        async with aclosing(
            self._stream_messages(
                messages,
                ready=_visible_text_ready,
                after_s=self.settings.ai_details_fallback_after_s,
                details=True,
            )
        ) as stream:
            async for piece in stream:
                pieces.append(piece)
        text = "".join(pieces).strip()
        if not text:
            raise LlmEmpty()
        return text

    async def close(self) -> None:
        if self._owns_http:
            await self._http.aclose()
