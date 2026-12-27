## Отчёт: 06
Статус: DONE

Изменённые файлы:
- `server/session_server/llm.py` — новый асинхронный OpenAI-совместимый SSE-клиент Kimi, `content` only, `max_tokens>=1000`; после ревью first-token timeout ограничен ожиданием первого content, последующие строки используют read timeout, `yield` вне `asyncio.timeout`.
- `server/session_server/prompts/answer_short.md` — новая системная подсказка hotkey: 1–3 предложения от первого лица, ошибки ASR/ITN, явный запрет выдумывать факты, без AUTO/1.
- `server/session_server/answer.py` — новый менеджер `request_answer`: выбор последней remote-реплики, контекст, started/delta/done, отмена superseded/stop, дедупликация request_id/utterance_id, ограниченная терминальная история; после ревью детерминированное `aclosing`, синхронное резервирование terminal до первого await, `terminal_sent` после send, запрет событий отменённого запроса и подавление начальных whitespace.
- `server/session_server/session.py` — подключение AnswerManager к WebSocket, `request_answer` в active/paused, отмена при stop/close.
- `server/session_server/app.py` — владение KimiClient в lifespan и внедрение в Session; внешние сервисы остаются заменяемыми в тестах.
- `server/session_server/settings.py` — `AI_API_BASE`, `AI_API_KEY`, `AI_MODEL=kimi-k2.5`, `AI_MAX_TOKENS=1500`, тайм-ауты и лимит истории ответов.
- `server/tests/test_answer.py` — 14 offline-тестов fake stream, SSE, отмены, дедупликации, ошибок/тайм-аутов, логов, WebSocket.
- `server/tests/test_answer_review1.py` — 13 регрессионных offline-тестов: медленный SSE/send, настоящая гонка send(answer_done) под send_lock, terminal done/cancelled/error, replay pending/sent, отмена send, aclose, whitespace, MockTransport-логи 401/500/timeout.
- `server/tests/test_integration_answer.py` — integration: одна фикстура → transcript_final → request_answer → непустой ответ реального Kimi.
- `server/Dockerfile`, `server/Dockerfile.dockerignore` — production-образ uv sync `--frozen --no-dev`, non-root UID/GID 10001, Uvicorn; Dockerfile-specific ignore для build context корня, `client/` в контекст не попадает. Неиспользуемый `server/.dockerignore` удалён по рекомендации ревью.
- `deploy/compose.yml` — app+Caddy, только внешний HTTPS Caddy, env_file корневого `.env`, healthcheck app, SearXNG оставлен без внешнего порта и не используется приложением; после ревью SESSION_TOKEN не подставляется из shell.
- `deploy/Caddyfile` — reverse_proxy на app, TLS internal/ACME через `TLS_DIRECTIVE`; комментарий исправлен под фактические переменные.
- `deploy/.env.example` — несекретные PUBLIC_HOST/HTTPS_PORT/TLS_DIRECTIVE, SEARXNG_SECRET отдельно от AI/SESSION.
- `deploy/README.md` — запуск, переменные, генерация SESSION_TOKEN, internal CA/ACME, доверие на Windows, проверка WSS.
- `bench/answer_latency.py` — скрипт ровно 20 последовательных замеров request_answer→первый delta, без текстов диалога/ответов/ключа в JSON и выводе.
- `reports/stage1/answer_latency.json` — фактические 20 TTFT и агрегаты, без текстов/секретов.
- `reports/stage1/server_answer.md` — этот отчёт.
- Новых Python-зависимостей в задаче 06 не добавлено: использованы уже установленные `httpx`, FastAPI, pydantic-settings.
- `shared/protocol.md`, `PLAN.md`, `STATUS.md`, `client/` исполнителем не изменялись. Изменения `client/` и `STATUS.md` в рабочем дереве относятся к координатору/параллельной задаче 07 и в коммит 06 не входят.

Команды проверки и их результат:
- До ревью: `timeout 120 docker compose -f compose.dev.yml run --rm py uv run pytest tests/test_answer.py -q` — **14 passed**.
- До ревью: `timeout 300 docker compose -f compose.dev.yml run --rm py uv run pytest -m 'not integration' -q` — **152 passed, 2 deselected**; только неблокирующее предупреждение Starlette TestClient.
- До ревью: `timeout 180 docker compose -f compose.dev.yml run --rm -e SESSION_TOKEN=integration-local-token py uv run pytest tests/test_integration_answer.py -m integration -q` — **1 passed in 4.71s**: фикстура → реальный GigaAM → request_answer → непустой Kimi short; выполнен один раз. Этот результат относится к коду **до исправлений первого круга ревью**.
- До ревью: `timeout 600 docker compose -f compose.dev.yml run --rm -e PYTHONPATH=/work/server py uv run python ../bench/answer_latency.py --count 20 --out ../reports/stage1/answer_latency.json` — **20/20 первых delta, ошибок 0**; один последовательный прогон. Эти метрики также относятся к коду **до исправлений первого круга ревью**.
- `timeout 300 docker compose -f deploy/compose.yml build app` — образ собран успешно, production sync 29 пакетов, non-root.
- `timeout 120 env SEARXNG_SECRET=offline-compose-smoke PUBLIC_HOST=localhost HTTPS_PORT=8443 TLS_DIRECTIVE=internal SESSION_TOKEN=integration-local-token docker compose -f deploy/compose.yml up -d --force-recreate app caddy` — app Healthy, Caddy Started.
- `curl --insecure https://localhost:8443/healthz` — **HTTP 200**, `{"status":"ok","asr":"ready"}`.
- Авторизованный WebSocket Upgrade через Caddy — **101 Switching Protocols**; без правильного Bearer — **HTTP 401**. Проверка сделана curl HTTP/1.1 Upgrade; ожидание `hello` после Upgrade оборвано max-time curl, не выдаётся за полный hello/smoke клиента.
- Логи smoke проверены автоматически: тестовый SESSION_TOKEN и `AI_API_KEY` (имя/значение) отсутствуют. Тексты диалога/ответы туда не записывались.
- `docker compose -f deploy/compose.yml down` — app/Caddy/сеть удалены; оба `ps --all` в конце пустые.
- `timeout 60 docker compose -f compose.dev.yml run --rm py uv run python -m compileall -q session_server ../bench/answer_latency.py` — успешно.
- `git diff --check` — успешно; только предупреждение LF/CRLF чужого `client/Session.Client.sln`.

Проверки после первого круга ревью:
- `timeout 120 docker compose -f compose.dev.yml run --rm py uv run pytest tests/test_answer_review1.py tests/test_answer.py -q` — **22 passed**.
- `timeout 180 docker compose -f compose.dev.yml run --rm py uv run pytest tests/test_session_server.py tests/test_session_review1.py tests/test_answer.py tests/test_answer_review1.py -q` — **47 passed**.
- `timeout 300 docker compose -f compose.dev.yml run --rm py uv run pytest -m 'not integration' -q` — **160 passed, 2 deselected**.
- Строго с `env -u SESSION_TOKEN`: `docker compose -f deploy/compose.yml config --services` — app/caddy/searxng; `build app` — успешно, build context **18,65 kB**, `client/` не входит; `up -d app caddy` — app Healthy/Caddy Started; `ps` — оба сервиса запущены; `down` — удалены.
- При отсутствующем SESSION_TOKEN в корневом `.env` healthz работает, WSS отклоняется 401 — ожидаемая обязательная настройка пользователя. Для авторизованного smoke строго без SESSION_TOKEN в shell использован временный env_file в `/tmp/opencode` через Compose override: healthz HTTP 200, WSS **101 Switching Protocols**.
- `env -u SESSION_TOKEN ... docker compose ... ps --all && ... down -v` — контейнеры, сеть и тестовые volumes `session_caddy_data`, `session_caddy_config` удалены; финальные `ps --all` dev/deploy пустые.
- `git diff --check` — успешно; только прежнее предупреждение LF/CRLF чужого `client/Session.Client.sln`.
- После PASS ревьюера ровно один раз выполнен `timeout 180 docker compose -f compose.dev.yml run --rm -e SESSION_TOKEN=integration-local-token py uv run pytest tests/test_integration_answer.py -m integration -q` на итоговом коде: **1 passed, 1 warning in 4.71s**. Фикстура → реальный GigaAM → `transcript_final` → `request_answer` → непустой ответ Kimi. 20 замеров не повторялись.

Проверки после второго круга ревью (гонка terminal):
- `timeout 120 docker compose -f compose.dev.yml run --rm py uv run pytest tests/test_answer_review1.py tests/test_answer.py -q` — **27 passed**.
- `timeout 300 docker compose -f compose.dev.yml run --rm py uv run pytest -m 'not integration' -q` — **165 passed, 2 deselected**.
- `git diff --check` — успешно; только прежнее предупреждение LF/CRLF чужого `client/Session.Client.sln`.
- dev/deploy `ps --all` — контейнеров нет. Integration и 20 сетевых замеров не повторялись.

Что проверено / что не проверено:
- Проверено: hotkey без AUTO/1; SSE только `content`, reasoning_content отбрасывается; модель и `max_tokens=1500` в фактическом payload; started→short delta(seq=0…)→done, done.short равен конкатенации дельт; один повтор пустого видимого ответа; llm_timeout/llm_unavailable/llm_empty с request_id/retryable; отмена старого потока до started нового; отмена stop; идентичный replay повторяет только фактически отправленный терминал, конфликт request_id — duplicate_request, активная та же реплика — request_in_progress; ограничение истории.
- Ревью 1: MockTransport подтверждает завершение done, если следующий content дольше first-token timeout, но в пределах read timeout; send/send_lock дольше first-token timeout не отменяет генерацию. `yield` находится вне `asyncio.timeout`, поток закрывается `aclose()` в `finally`.
- Ревью 2 (второй круг): `_emit` синхронно резервирует `entry.terminal` **до первого await**, поэтому новый request во время медленного `send(answer_done)` не может создать `answer_cancelled` того же ID. `cancel_active` не отправляет второй terminal и не отменяет уже отправляемый terminal. `terminal_sent=True` устанавливается только после успешного send; replay pending молчит, replay sent повторяет исходный terminal. При отмене/исключении send резервирование снимается только для того же event, без противоречивого terminal.
- Настоящий тест держит old task внутри `send(answer_done)` под `send_lock`, запускает новый request и проверяет один done без cancelled. Отдельно проверены done/cancelled/error, replay до/после отправки и отмена send. Искусственная подстановка `entry.terminal` из теста убрана: pending получается реальными `_emit`/`cancel_active`.
- Ревью 4: настоящий KimiClient + MockTransport на 401/500 с секретом в теле ответа и httpx.ReadTimeout, caplog DEBUG включая httpx/httpcore: ключ, подсказка, контекст и тело ответа отсутствуют; ошибки преобразуются соответственно в `llm_unavailable` и `llm_timeout`.
- Начальные whitespace перед первым видимым content не порождают delta и не считаются ответом; empty retry сохраняет seq от 0.
- Проверено на реальных сервисах: integration Kimi выполнен до ревью и затем ровно один раз повторён после PASS на итоговом коде — **1 passed**. 20 последовательных TTFT выполнены только до ревью и не повторялись; эти метрики не выдаются за замер итогового кода.
- Проверено развёртывание: app non-root, healthz через Caddy, авторизованный WSS Upgrade и отказ без токена. Полный Windows WsSmoke/hello с доверенным CA не выполнялся — `client/` не трогал, задача 07 ждёт PASS 06.
- Не проверено: ACME с публичным DNS/доменом, доверие internal CA на реальной Windows, реальный звонок/задержка端到端, долгая нагрузка. SearXNG не запускался и не вызывался — это намеренно вне scope этапа 1.
- Ревьюер дал **PASS**. После PASS ровно один повторный integration на итоговом коде прошёл: **1 passed**. Коммит исполнителем не создаётся.

Метрики 20 последовательных замеров (kimi-k2.5, код до исправлений ревью):
- `request_answer → первый answer_delta`: p50 = **3,7145 с**, p95 = **4,6399 с**, успешно **20/20**, ошибок 0.
- Консервативная сумма с эталонным ASR remote из этапа 0 (p50/p95 = 0,361/0,778 с): p50 = **4,0755 с**, p95 = **5,4179 с**.
- Сравнение с целью PLAN: **p95 ≤ 6 с проходит расчётно**, **p50 ≤ 4 с не проходит** на 0,0755 с. Это сумма перцентилей раздельных прогонов, не p50/p95 единого端到端 распределения; VAD-пауза 0,7 с не включена, как и в эталонной метрике.
- **Ограничение замера:** использована одна короткая синтетическая реплика, а не контекст 3–4 тыс. токенов и не полный реальный диалог. Поэтому TTFT может быть ниже, чем на рабочем длинном контексте; результаты не обобщаются на端到端 звонок и относятся к версии до исправлений ревью.

Что должен проверить пользователь вручную (Windows, реальный звонок):
- Установить внутренний root CA по `deploy/README.md` или настроить ACME, затем проверить Windows WsSmoke: `hello_ack`, start, transcript_final, request_answer/answer_delta/done, stop.
- На реальном звонке проверить качество/отсутствие выдуманных фактов, отмену устаревшего ответа новой горячей клавишей и полную задержку от конца вопроса.

Двоякие места плана и принятое решение:
- Для hotkey использован прямой short-вызов Kimi без классификатора и AUTO/1, как требуют протокол §3.1/§7 и дополнение координатора; AUTO/1 оставлен только этапу 2 и не реализован.
- Пустой ответ повторяется один раз; ошибки сети/тайм-аута автоматически не повторяются, чтобы не создавать неявную дополнительную нагрузку.
- Для TLS выбран параметризованный Caddyfile: internal по умолчанию, email ACME в `TLS_DIRECTIVE` для публичного хоста; проверен только internal, ACME требует реального домена пользователя.
- В скрипте 20 замеров ASR не вызывался повторно: одна синтетическая финальная реплика в памяти, реальный только Kimi. Это измеряет точно требуемый интервал request_answer→первый delta и не нагружает общий GigaAM.

Блокеры и вопросы пользователю:
- Блокеров реализации нет. Расчётная цель p50 с ASR немного превышена; факт зафиксирован без подгонки и повторных прогонов.
- Для production ACME нужен публичный hostname/email пользователя; для Windows нужна установка доверенного internal CA либо ACME.
