"""Общие настройки тестов."""

import pytest


@pytest.fixture(autouse=True)
def _no_fallback_model_from_environment(monkeypatch):
    # Задача 19.2: запасная модель из .env/окружения контейнера не должна включать
    # hedged request в тестах, которые её не проверяют (пустое значение в окружении
    # главнее .env; тесты запасной модели задают ai_fallback_model явно).
    monkeypatch.setenv("AI_FALLBACK_MODEL", "")
    # Ключ и адрес запасной модели из окружения тоже не должны попадать в тесты:
    # иначе тест правил ключей видит чужой ключ (и печатает его при падении).
    monkeypatch.setenv("AI_FALLBACK_API_KEY", "")
    monkeypatch.setenv("AI_FALLBACK_API_BASE", "")
