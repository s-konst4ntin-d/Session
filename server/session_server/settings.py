"""Настройки сервера из окружения; секреты никогда не выводятся в журнал."""

from __future__ import annotations

import json
from functools import lru_cache
from pathlib import Path
from typing import Annotated

from pydantic import Field, SecretStr, field_validator
from pydantic_settings import BaseSettings, NoDecode, SettingsConfigDict


class Settings(BaseSettings):
    """Параметры задачи 05 с безопасными ограничениями памяти и ожидания."""

    model_config = SettingsConfigDict(
        env_file=(Path(__file__).resolve().parents[2] / ".env"),
        env_file_encoding="utf-8",
        extra="ignore",
    )

    session_token: SecretStr | None = None
    host: str = "0.0.0.0"
    port: int = Field(default=8765, ge=1, le=65535)

    asr_base_url: str = "http://asr.lan:9876"
    asr_model: str = "gigaam-v3-rnnt"
    asr_timeout_s: float = Field(default=15.0, gt=0, le=300)
    asr_health_interval_s: float = Field(default=30.0, gt=0, le=3600)
    asr_slots: int = Field(default=2, ge=1, le=2)
    asr_queue_limit: int = Field(default=32, ge=1, le=256)
    asr_partial_interval_s: float = Field(default=1.2, ge=1.0, le=1.5)

    vad_threshold: float = Field(default=0.5, ge=0.01, le=0.99)
    vad_pause_ms: int = Field(default=700, ge=100, le=5000)
    vad_pause_remote_ms: int = Field(default=1000, ge=100, le=5000)
    vad_min_speech_ms: int = Field(default=100, ge=32, le=2000)
    vad_split_pause_ms: int = Field(default=100, ge=32, le=1000)
    vad_preroll_ms: int = Field(default=200, ge=0, le=1000)
    vad_padding_ms: int = Field(default=150, ge=0, le=1000)
    max_utterance_s: float = Field(default=12.0, gt=0.5, le=25)
    split_overlap_ms: int = Field(default=200, ge=0, le=1000)

    frame_ms: int = Field(default=20)
    max_audio_buffer_s: int = Field(default=30, ge=1, le=300)
    max_pending_pcm_bytes: int = Field(default=4096, ge=1024, le=1024 * 1024)
    context_max_chars: int = Field(default=14_000, ge=1000, le=100_000)

    hello_timeout_s: float = Field(default=10.0, gt=0, le=60)
    active_idle_timeout_s: float = Field(default=60.0, gt=0, le=3600)
    passive_idle_timeout_s: float = Field(default=600.0, gt=0, le=3600)
    pause_drain_timeout_s: float = Field(default=5.0, gt=0, le=60)

    ai_api_base: str = "https://llm-gateway.example.com/v1"
    ai_api_key: SecretStr | None = None
    ai_model: str = "kimi-k2.5"
    # Задача 15: ключ необязателен (локальный OpenAI-совместимый сервер без авторизации).
    # Доп. поля тела запроса, например {"chat_template_kwargs":{"enable_thinking":false}}
    # отключают рассуждения Qwen; для остальных моделей оставляйте пустыми.
    # NoDecode: пустая строка в .env не должна ронять запуск ошибкой разбора JSON.
    ai_extra_body: Annotated[dict, NoDecode] = Field(default_factory=dict)
    # Подробности по умолчанию идут через основного провайдера и модель. Другой
    # base без своего ключа вызывается без ключа: ключ основного шлюза чужому
    # адресу не передаётся.
    ai_details_api_base: str | None = None
    ai_details_api_key: SecretStr | None = None
    ai_details_model: str | None = None
    ai_details_extra_body: Annotated[dict | None, NoDecode] = None
    # Задача 19.2: запасная модель на случай перегрузки основной. Пустая
    # AI_FALLBACK_MODEL выключает механизм. Базовый адрес по умолчанию — как у
    # основной модели; ключ основного шлюза уходит только на тот же адрес. Доп. поля
    # тела запроса основной модели (Qwen) запасной не наследуются.
    ai_fallback_api_base: str | None = None
    ai_fallback_api_key: SecretStr | None = None
    ai_fallback_model: str = ""
    ai_fallback_extra_body: Annotated[dict, NoDecode] = Field(default_factory=dict)
    # Через сколько секунд без первого видимого токена (для AUTO/1 и подробностей —
    # без конца заголовка) параллельно запускается запасная модель.
    ai_fallback_after_s: float = Field(default=3.0, gt=0, le=60)
    ai_details_fallback_after_s: float = Field(default=5.0, gt=0, le=120)
    ai_max_tokens: int = Field(default=1500, ge=1000, le=32_000)
    ai_connect_timeout_s: float = Field(default=5.0, gt=0, le=60)
    ai_first_token_timeout_s: float = Field(default=30.0, gt=0, le=180)
    ai_read_timeout_s: float = Field(default=60.0, gt=0, le=300)
    answer_history_limit: int = Field(default=64, ge=1, le=256)
    answer_wait_final_s: float = Field(default=2.0, ge=0, le=10)
    answer_question_max_chars: int = Field(default=4000, ge=100, le=20_000)
    # Задача 16: реплика собеседника не позже этого времени после конца
    # отвеченного вопроса продолжает его (0 — окно выключено).
    answer_question_continue_s: float = Field(default=4.0, ge=0, le=30)
    # Задача 18: мягкий предел группы вопроса по времени речи (защита от бесконечного
    # монолога): начало не отбрасывается, группа закрывается и открывается новая.
    # Заменил прежний answer_question_max_age_s=45 с отбрасыванием начала (0 — без предела).
    answer_question_max_span_s: float = Field(default=120.0, ge=0, le=600)
    # Задача 18: повторный автоответ на ту же группу без вопросов не чаще раза в N с
    # (последняя фраза запускается отложенно, не теряется).
    answer_monologue_min_interval_s: float = Field(default=10.0, ge=0, le=300)
    # Задача 16.3: запасной поиск по тексту группы, если модель поставила
    # needs_search=false. По умолчанию выключен: на локальном Qwen с исправленной
    # подсказкой needs_search=true на 10/10 фактических вопросов, а правило по
    # словам даёт ложные срабатывания на бытовых вопросах.
    answer_search_fallback: bool = False

    # Задача 11: фоновое резюме длинного разговора. Вытесненные из окна контекста
    # реплики копятся; резюме обновляется, когда набралось trigger символов или
    # прошло interval секунд при наличии новых; итог не длиннее max символов.
    summary_trigger_chars: int = Field(default=3000, ge=100, le=20_000)
    summary_interval_s: float = Field(default=300.0, gt=0, le=3600)
    summary_max_chars: int = Field(default=1500, ge=200, le=6000)
    # Задача 11: сколько секунд живёт сессия после разрыва WebSocket (для возобновления).
    session_orphan_ttl_s: float = Field(default=120.0, gt=0, le=3600)

    searxng_url: str = "http://searxng:8080"
    search_timeout_s: float = Field(default=5.0, gt=0, le=60)
    search_page_budget_s: float = Field(default=2.5, gt=0, le=10)
    auto_answer_default: bool = False

    @field_validator("ai_extra_body", mode="before")
    @classmethod
    def _parse_extra_body(cls, value):
        # Пустая/пробельная строка = пустой словарь; иначе JSON-объект.
        if isinstance(value, str):
            value = json.loads(value) if value.strip() else {}
        return value

    @field_validator("ai_fallback_extra_body", mode="before")
    @classmethod
    def _parse_fallback_extra_body(cls, value):
        if isinstance(value, str):
            value = json.loads(value) if value.strip() else {}
        return value

    @field_validator("ai_details_extra_body", mode="before")
    @classmethod
    def _parse_details_extra_body(cls, value):
        # Пустая строка = «не задано» (подробности наследуют основные параметры
        # только при той же модели и том же провайдере, см. details_extra_body).
        if isinstance(value, str):
            value = json.loads(value) if value.strip() else None
        return value

    @property
    def details_api_base(self) -> str:
        return self.ai_details_api_base or self.ai_api_base

    @property
    def details_model(self) -> str:
        return self.ai_details_model or self.ai_model

    @property
    def details_api_key(self) -> SecretStr | None:
        if self.ai_details_api_key is not None and self.ai_details_api_key.get_secret_value():
            return self.ai_details_api_key
        if self.details_api_base.rstrip("/") == self.ai_api_base.rstrip("/"):
            return self.ai_api_key
        return None

    @property
    def details_extra_body(self) -> dict:
        if self.ai_details_extra_body is not None:
            return self.ai_details_extra_body
        # Параметры основной модели переносятся, только пока модель та же.
        same = self.details_model == self.ai_model and self.details_api_base.rstrip(
            "/"
        ) == self.ai_api_base.rstrip("/")
        return self.ai_extra_body if same else {}

    @property
    def fallback_enabled(self) -> bool:
        return bool(self.ai_fallback_model.strip())

    @property
    def fallback_api_base(self) -> str:
        return self.ai_fallback_api_base or self.ai_api_base

    @property
    def fallback_api_key(self) -> SecretStr | None:
        if self.ai_fallback_api_key is not None and self.ai_fallback_api_key.get_secret_value():
            return self.ai_fallback_api_key
        if self.fallback_api_base.rstrip("/") == self.ai_api_base.rstrip("/"):
            return self.ai_api_key
        return None

    @property
    def vad_model_path(self) -> Path:
        return Path(__file__).resolve().parent / "models" / "silero_vad.onnx"

    def model_post_init(self, __context, /) -> None:
        if self.frame_ms not in (20, 40):
            raise ValueError("frame_ms должен быть 20 или 40")
        if self.split_overlap_ms >= self.max_utterance_s * 1000 / 2:
            raise ValueError("перекрытие слишком велико для предела фразы")


@lru_cache
def get_settings() -> Settings:
    return Settings()
