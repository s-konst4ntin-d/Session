"""asr_latency.py — задержка распознавания по длине фразы (PLAN.md «Этап 0», базовые замеры).

Длины фраз 1/2/3/5/8/12/17 с (склейка фикстур), по N запросов на точку,
метрики p50/p95. Режимы параллельности: 1 (одиночные), 2 и 3 параллельных
запроса — чтобы увидеть поведение при переполнении пула (pool_size: 2).

Запуск:
  docker compose -f compose.dev.yml run --rm py uv run --group bench python ../bench/asr_latency.py
Ограничение задачи 01: не более двух полных прогонов на развёрнутом сервере.
"""

from __future__ import annotations

import argparse
import asyncio
import json
import sys
import time
from pathlib import Path

import httpx
import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
from asr_common import (  # noqa: E402
    AsrClient,
    AsrError,
    DEFAULT_BASE_URL,
    SAMPLE_RATE,
    make_wav_bytes,
    stats,
)
from make_fixtures import fixture_files  # noqa: E402

DURATIONS = [1, 2, 3, 5, 8, 12, 17, 25, 35]
PARALLEL_MODES = [1, 2, 3]


def synth_phrase_pcm(total_sec: float, fixtures_dir: Path) -> np.ndarray:
    """Речь из фикстур суммарной длительности ~total_sec (без тишины по краям)."""
    import soundfile as sf

    files = fixture_files(fixtures_dir)
    if not files:
        raise SystemExit(f"Фикстуры не найдены в {fixtures_dir}; см. bench/make_fixtures.py")
    parts: list[np.ndarray] = []
    total = 0.0
    idx = 0
    while total < total_sec and idx < len(files) * 4:
        data, sr = sf.read(str(files[idx % len(files)]), dtype="float32")
        if len(data.shape) > 1:
            data = data.mean(axis=1)
        if sr != SAMPLE_RATE:  # piper пишет 22050 Гц — приводим к 16 кГц
            new_len = int(len(data) * SAMPLE_RATE / sr)
            data = np.interp(
                np.linspace(0.0, 1.0, new_len, endpoint=False),
                np.linspace(0.0, 1.0, len(data), endpoint=False),
                data,
            ).astype(np.float32)
        parts.append(data)
        total += len(data) / SAMPLE_RATE
        idx += 1
        if total < total_sec:
            parts.append(np.zeros(int(0.25 * SAMPLE_RATE), dtype=np.float32))
    pcm = np.concatenate(parts)
    return pcm[: int(total_sec * SAMPLE_RATE)]


async def run_point(
    client: AsrClient,
    wav: bytes,
    requests: int,
    parallel: int,
    shared: httpx.AsyncClient,
) -> dict:
    """N запросов к точке, не более `parallel` одновременно; возвращает статистику.

    Ошибки (ReadError при переполнении пула, тайм-ауты) фиксируются в errors
    и не включаются в статистику задержек.
    """
    sem = asyncio.Semaphore(parallel)
    latencies: list[float] = []
    errors = 0

    async def one() -> None:
        nonlocal errors
        async with sem:
            try:
                resp = await client.transcribe(wav, client=shared)
                latencies.append(resp.elapsed)
            except AsrError:
                errors += 1

    started = time.perf_counter()
    await asyncio.gather(*[one() for _ in range(requests)])
    wall = time.perf_counter() - started
    result = stats(latencies)
    result.update(
        {
            "requests": requests,
            "completed": len(latencies),
            "errors": errors,
            "wall_sec": round(wall, 3),
            "throughput_rps": round(len(latencies) / wall, 3) if wall > 0 else None,
        }
    )
    return result


async def main_async(args: argparse.Namespace) -> dict:
    client = AsrClient(base_url=args.base_url, timeout=args.timeout)
    fixtures_dir = Path(args.fixtures).resolve()
    durations = [d for d in DURATIONS if d <= args.max_duration]
    modes = [m for m in PARALLEL_MODES if m <= args.parallel]

    # Прогрев модели одним коротким запросом (как будет делать сервер помощника).
    warm_wav = make_wav_bytes(synth_phrase_pcm(1.0, fixtures_dir))
    await client.transcribe(warm_wav)

    results: dict[str, dict] = {}
    async with httpx.AsyncClient(timeout=args.timeout) as shared:
        for dur in durations:
            wav = make_wav_bytes(synth_phrase_pcm(float(dur), fixtures_dir))
            for par in modes:
                key = f"{dur}s_x{par}"
                print(f"Точка {key}: {args.requests} запросов...", flush=True)
                results[key] = await run_point(client, wav, args.requests, par, shared)
    return {
        "base_url": args.base_url,
        "durations_sec": durations,
        "parallel_modes": modes,
        "requests_per_point": args.requests,
        "points": results,
    }


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--base-url", default=DEFAULT_BASE_URL, help="адрес сервера распознавания")
    parser.add_argument("--fixtures", default=str(Path(__file__).resolve().parent / "fixtures"), help="каталог фикстур WAV")
    parser.add_argument("--requests", type=int, default=20, help="запросов на точку")
    parser.add_argument("--parallel", type=int, default=3, help="максимальный режим параллельности (1/2/3)")
    parser.add_argument("--max-duration", type=int, default=35, help="максимальная длина фразы из шкалы")
    parser.add_argument("--timeout", type=float, default=180.0, help="тайм-аут запроса, с")
    parser.add_argument("--out", default="", help="записать JSON в файл")
    args = parser.parse_args()

    result = asyncio.run(main_async(args))
    print(json.dumps(result, ensure_ascii=False, indent=2))
    if args.out:
        Path(args.out).parent.mkdir(parents=True, exist_ok=True)
        Path(args.out).write_text(json.dumps(result, ensure_ascii=False, indent=2))
        print(f"JSON записан: {args.out}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
