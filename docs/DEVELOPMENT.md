# Session — помощник для звонков

Windows-клиент раздельно захватывает ваш микрофон и звук приложения звонка, сервер распознаёт речь (GigaAM) и подсказывает ответы (Kimi). Полный план — `PLAN.md`, статус — `STATUS.md`.

## Структура

- `PLAN.md` — план (источник истины).
- `agents/` — правила команды агентов, роли, `runner.py`, утверждение волн (`state/waves.json`).
- `tasks/` — задания: `NN_*.md` для исполнителей, `wave-N_coordinator.md` для координатора.
- `server/`, `bench/`, `deploy/` — сервер, замеры, развёртывание (python-dev).
- `client/` — Windows-клиент (csharp-dev).
- `shared/` — протокол клиент ↔ сервер.
- `reports/` — отчёты замеров.

## Работа с агентами (на сервере dev-server.lan)

```bash
cd ~/projects/Session
# 1. Пользователь утверждает волну: approved=true в agents/state/waves.json и коммит.
# 2. Запуск координатора волны:
python3 agents/runner.py start coordinator --task tasks/wave-0_coordinator.md --wave wave-0
python3 agents/runner.py wait <id>
python3 agents/runner.py logs <id>
```

Сессии видны в Paseo с префиксом `SES/<роль>/<задание>`.

## Окружение разработки

```bash
docker compose -f compose.dev.yml run --rm py uv run pytest
docker compose -f compose.dev.yml run --rm dotnet dotnet test Session.Client.sln
```

Секреты — только в `.env` (не коммитится), пример — `.env.example`.
