# syntax=docker/dockerfile:1
FROM ghcr.io/astral-sh/uv:python3.12-bookworm-slim

ENV UV_PROJECT_ENVIRONMENT=/opt/session-venv \
    UV_LINK_MODE=copy \
    PYTHONDONTWRITEBYTECODE=1 \
    PYTHONUNBUFFERED=1 \
    PATH="/opt/session-venv/bin:$PATH"

WORKDIR /app
COPY server/pyproject.toml server/uv.lock ./
RUN --mount=type=cache,target=/root/.cache/uv \
    uv sync --frozen --no-dev --no-default-groups
COPY server/session_server ./session_server

RUN groupadd --gid 10001 session && useradd --uid 10001 --gid session --no-create-home session \
    && chown -R session:session /app /opt/session-venv
USER 10001:10001
EXPOSE 8765
CMD ["uvicorn", "session_server.app:app", "--host", "0.0.0.0", "--port", "8765"]
