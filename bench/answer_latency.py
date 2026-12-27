"""20 последовательных замеров hotkey TTFT на текущем сервере (задача 06).

Запуск один раз из compose.dev.yml; ключ берётся из .env. ASR не нагружается:
одна синтетическая реплика находится в памяти сессии, сеть используется только
для 20 последовательных вызовов реального Kimi. Тексты не выводятся и не пишутся.
"""

from __future__ import annotations

import argparse
import asyncio
import json
import statistics
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "server"))

from session_server.answer import AnswerManager  # noqa: E402
from session_server.context import FinalUtterance, SessionContext  # noqa: E402
from session_server.llm import KimiClient  # noqa: E402
from session_server.protocol import RequestAnswer  # noqa: E402
from session_server.settings import Settings  # noqa: E402


def percentile(values: list[float], percent: int) -> float:
    ordered = sorted(values)
    rank = (len(ordered) - 1) * percent / 100
    low = int(rank)
    high = min(low + 1, len(ordered) - 1)
    return ordered[low] + (ordered[high] - ordered[low]) * (rank - low)


async def run(count: int) -> dict:
    settings = Settings()
    if not settings.ai_api_key:
        raise RuntimeError("AI_API_KEY не задан в окружении")
    if count != 20:
        raise ValueError("Задача 06 разрешает ровно 20 последовательных замеров")
    client = KimiClient(settings)
    latencies: list[float] = []
    errors: list[str] = []
    context = SessionContext()
    context.add(FinalUtterance(
        "u_remote_bench", "remote", "Когда будет готов краткий ответ?", 0, 1_000_000
    ))
    first_delta: asyncio.Event
    started = 0.0

    async def send(message: dict) -> None:
        if message["type"] == "answer_delta" and not first_delta.is_set():
            latencies.append(time.perf_counter() - started)
            first_delta.set()
        elif message["type"] == "error":
            errors.append(message["code"])

    manager = AnswerManager("s_bench", context, client, send, history_limit=32)
    try:
        for index in range(count):
            first_delta = asyncio.Event()
            started = time.perf_counter()
            request = RequestAnswer(
                session_id="s_bench", request_id=f"r_bench_{index:02d}"
            )
            await manager.handle(request)
            active = manager.active
            assert active is not None and active.task is not None
            await active.task
        return {
            "count": count,
            "successful_first_delta": len(latencies),
            "errors": errors,
            "ttft_seconds": [round(value, 4) for value in latencies],
            "p50_seconds": round(statistics.median(latencies), 4) if latencies else None,
            "p95_seconds": round(percentile(latencies, 95), 4) if latencies else None,
            "model": settings.ai_model,
            "asr_reference_p50_seconds": 0.361,
            "asr_reference_p95_seconds": 0.778,
        }
    finally:
        await manager.close()
        await client.close()


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--count", type=int, default=20)
    parser.add_argument("--out", type=Path, required=True)
    args = parser.parse_args()
    result = asyncio.run(run(args.count))
    args.out.parent.mkdir(parents=True, exist_ok=True)
    args.out.write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    # Безопасный вывод только метрик; текста диалога и ключа нет.
    print(json.dumps({key: value for key, value in result.items() if key != "ttft_seconds"}, ensure_ascii=False))


if __name__ == "__main__":
    main()
