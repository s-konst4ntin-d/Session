# Задача 14. Среда разработки: integration по умолчанию выключен, свой SearXNG для тестов

Роль: `python-dev`. Зависимости: 09b принята. Волна: wave-2c.

## Контекст (ревью и работа wave-2b, 2026-11-28)
- Ревьюер запустил `uv run pytest` по команде из `agents/roles/reviewer.md` и тем самым случайно выполнил integration-тесты против реальных Kimi и GigaAM. Лимит запросов задачи был нарушен.
- Исполнитель 09b поднимал SearXNG через временный compose в `/tmp/opencode`. Это отступление от правил среды, и оно появилось не случайно: `deploy/compose.dev-searxng.yml` работает в compose-проекте `session` и использует тот же сервис `searxng`, что и тестовый сервер пользователя (`session-searxng`). Его `up`/`down` может пересоздать или остановить контейнер пользователя.

## Что сделать
1. `server/pyproject.toml`: integration-тесты по умолчанию **не запускаются** (`addopts` с `-m "not integration"`). Явный запуск: `uv run pytest -m integration` (проверь, что `-m` в командной строке переопределяет `addopts`). Маркер и сами тесты не менять и не ослаблять.
2. `compose.dev.yml`: добавить сервис `searxng` с профилем `search`, у которого собственное имя контейнера в проекте `session-dev`. Конфигурацию взять из `deploy/searxng/` (только чтение, монтирование `:ro`). Порт на хост не публиковать, сервис доступен из `py` по имени `searxng`. Запуск: `docker compose -f compose.dev.yml --profile search up -d searxng`, остановка: `... --profile search down`, либо `stop searxng` + `rm -f searxng`.
3. `deploy/compose.dev-searxng.yml` удалить. Ссылки на него в `bench/README.md` и в комментариях заменить новой командой. Старые задания в `tasks/` и отчёты в `reports/` не трогать.
4. Проверить, что dev-SearXNG, поднятый из `py`, отдаёт JSON: один запрос через `curl` или Python, не больше 3 запросов. Kimi и GigaAM не вызывать.
5. Убедиться, что контейнеры пользователя (`session-app-1`, `session-caddy-1`, `session-searxng`) **не пересоздавались**: сравнить `docker ps --format '{{.Names}} {{.CreatedAt}}'` до и после работы. После работы dev-SearXNG остановить.

## Зона файлов
`server/pyproject.toml`, `compose.dev.yml` (назначен этой задаче), `deploy/compose.dev-searxng.yml` (удаление), `bench/README.md`.

## Критерии готовности
- `docker compose -f compose.dev.yml run --rm py uv run pytest` — зелёный, integration пропущены (в выводе видно `deselected`).
- `... uv run pytest -m integration --collect-only` собирает integration-тесты. Сами тесты **не запускать**.
- dev-SearXNG поднимается, отвечает и останавливается; контейнеры пользователя не тронуты.
