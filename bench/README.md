# Замеры этапа 0: распознаватель GigaAM, Kimi, SearXNG.

Скрипты запускаются из контейнера py:
  docker compose -f compose.dev.yml run --rm py uv run --group bench python ../bench/<script>.py --help

Результаты прогонов — в reports/stage0/ (в git), сырые данные — asr_*.json,
llm_*.json, search_*.json.

## Kimi (задача 02)

  docker compose -f compose.dev.yml run --rm py uv run --group bench \
      python ../bench/llm_latency.py --mode short --out ../reports/stage0/llm_short.json

Режимы: models (список моделей), short (краткий ответ), struct
(структурированный JSON автоответа), compare (сравнение моделей, --models
и --count). Ключ — AI_API_KEY из .env (подхватывается compose).

## SearXNG (задача 02)

Подготовка: скопируйте `deploy/.env.example` в `deploy/.env` и задайте
`SEARXNG_SECRET`. Этот файл содержит ТОЛЬКО секрет SearXNG (права 600,
игнорируется git); AI-ключи из корневого `.env` в SearXNG не передаются.

Standalone-запуск из корня (Compose автоматически читает deploy/.env):
  docker compose -f deploy/compose.yml up -d searxng
Стоп:
  docker compose -f deploy/compose.yml down

Для замера из контейнера py используется отдельный dev-SearXNG (проект
session-dev, не затрагивает контейнеры проекта session):
  docker compose -f compose.dev.yml --profile search up -d searxng
  docker compose -f compose.dev.yml run --rm -e SEARXNG_URL=http://searxng:8080 \
      py uv run --group bench python ../bench/search_latency.py \
      --out ../reports/stage0/search_latency.json

Порт dev-SearXNG на хост не публикуется, он доступен из py по имени searxng.
После замера: docker compose -f compose.dev.yml --profile search down

## Формат эталона для WER (data/wer/manifest.tsv)

Колонки: `путь_к_wav<TAB>эталонный текст` (пути относительно каталога манифеста).

Числа пишите **цифрами**, как их произносит распознаватель с включённым ITN:
«15:30», «3,5», «150000». Если написать словами («пятнадцать тридцать»),
WER по числам будет близок к 100 % — это не ошибка распознавания, а
несопоставимость эталона.

Латиница: регистр и пунктуация не важны («PostgreSQL» = «postgresql»),
но состав символов важен: «TCP/IP» ≠ «TCPIP».

Пустые строки и строки, начинающиеся с `#`, игнорируются.

