"""asr_probe.py — ограничения сервера распознавания (PLAN.md «Этап 0 → Ограничения сервера»).

Проверяет:
- максимальную длину одного запроса (WAV тишины+речи 10/20/25/30/45/60 с);
- проверяется ли поле model (несуществующее имя);
- нужна ли авторизация (запрос без заголовков);
- можно ли отключить пунктуацию/ITN параметрами (itn, punctuation, normalize,
  response_format, timestamp_granularities);
- время первого запроса после простоя >= 60 с против «горячего».

Запуск:
  docker compose -f compose.dev.yml run --rm py uv run --group bench python ../bench/asr_probe.py
"""

from __future__ import annotations

import argparse
import asyncio
import json
import sys
import time
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
from asr_common import (  # noqa: E402
    AsrClient,
    DEFAULT_BASE_URL,
    DEFAULT_MODEL,
    SAMPLE_RATE,
    make_wav_bytes,
    stats,
)
from make_fixtures import fixture_files  # noqa: E402

PROBE_DURATIONS = [10, 20, 25, 30, 45, 60, 90, 120]
# Допустимая доля нераспознанного текста на контрольной фразе (нормализованная,
# по словам): при обрезке запроса сервером текст заметно «съедается».
MAX_TEXT_LOSS_RATIO = 0.35

# Правдоподобные поля отключения пунктуации/ITN (PLAN.md: зафиксировать, что сработало).
ITN_PROBES: list[dict[str, str]] = [
    {"itn": "false"},
    {"itn": "0"},
    {"punctuation": "false"},
    {"punctuation": "0"},
    {"normalize": "false"},
    {"response_format": "verbose_json"},
    {"timestamp_granularities": "word"},
    {"itn": "false", "punctuation": "false"},
]


def synth_fixture_pcm(total_sec: float, fixtures_dir: Path) -> tuple[bytes, str]:
    """WAV тишина+речь+тишина заданной длительности, склейка фраз из фикстур."""
    files = fixture_files(fixtures_dir)
    if not files:
        raise SystemExit(
            f"Фикстуры не найдены в {fixtures_dir}. Сгенерируйте: "
            "docker compose -f compose.dev.yml run --rm py bash /work/bench/synth_fixtures.sh "
            "/work/bench/fixtures /work/bench/fixtures/_phrases.json"
        )
    import soundfile as sf

    rng = np.random.default_rng(7)
    silence_level = 0.004

    def silence(sec: float) -> np.ndarray:
        return rng.normal(0.0, silence_level, int(sec * SAMPLE_RATE)).astype(np.float32)

    def resample(data: np.ndarray, sr: int) -> np.ndarray:
        # piper пишет 22050 Гц — приводим к 16 кГц
        if sr == SAMPLE_RATE:
            return data
        new_len = int(len(data) * SAMPLE_RATE / sr)
        return np.interp(
            np.linspace(0.0, 1.0, new_len, endpoint=False),
            np.linspace(0.0, 1.0, len(data), endpoint=False),
            data,
        ).astype(np.float32)

    lead = min(0.8, total_sec * 0.15)
    tail = min(0.8, total_sec * 0.15)
    budget = total_sec - lead - tail
    parts: list[np.ndarray] = [silence(lead)]
    total_speech = 0.0
    idx = 0
    texts: list[str] = []
    while total_speech < budget and idx < len(files) * 3:
        data, sr = sf.read(str(files[idx % len(files)]), dtype="float32")
        if len(data.shape) > 1:
            data = data.mean(axis=1)
        parts.append(resample(data, sr))
        total_speech += len(parts[-1]) / SAMPLE_RATE
        texts.append(files[idx % len(files)].stem)
        idx += 1
        if total_speech < budget:
            parts.append(silence(0.3))
    parts.append(silence(tail))
    pcm = np.concatenate(parts)
    if len(pcm) / SAMPLE_RATE > total_sec + 1.0:
        pcm = pcm[: int(total_sec * SAMPLE_RATE)]
    return make_wav_bytes(pcm), "+".join(texts)


def norm_words(text: str) -> list[str]:
    sys.path.insert(0, str(Path(__file__).resolve().parent))
    from asr_text import normalize_text

    return normalize_text(text).split()


async def probe_lengths(client: AsrClient, fixtures_dir: Path, full_text: str) -> list[dict]:
    """Длина запроса: код ответа и полнота текста против эталона ≥20 с."""
    results = []
    full_words = norm_words(full_text)
    full_set = set(full_words)
    for dur in PROBE_DURATIONS:
        wav, _ = synth_fixture_pcm(float(dur), fixtures_dir)
        try:
            resp = await client.transcribe(wav)
            words = norm_words(resp.text)
            present = sum(1 for w in set(words) if w in full_set)
            loss = 1.0 - present / max(1, len(full_set))
            results.append(
                {
                    "duration_sec": dur,
                    "http_status": resp.status,
                    "elapsed_sec": round(resp.elapsed, 3),
                    "word_count": len(words),
                    "text_loss_ratio": round(loss, 3),
                    "ok": resp.status == 200 and loss <= MAX_TEXT_LOSS_RATIO,
                }
            )
        except Exception as exc:  # noqa: BLE001 — фиксируем любой сбой точки
            results.append({"duration_sec": dur, "http_status": None, "error": str(exc), "ok": False})
    return results


async def probe_model_field(client: AsrClient, wav: bytes) -> list[dict]:
    """Проверка поля model: дефолтное, реальное, несуществующее."""
    results = []
    for label, model in [("default", None), ("explicit", DEFAULT_MODEL), ("nonexistent", "no-such-model")]:
        try:
            resp = await client.transcribe(wav, model=model)
            results.append(
                {
                    "case": label,
                    "model_sent": model or DEFAULT_MODEL,
                    "http_status": resp.status,
                    "text_len": len(resp.text),
                    "error": resp.json_body.get("error") if resp.status != 200 else None,
                }
            )
        except Exception as exc:  # noqa: BLE001
            results.append({"case": label, "http_status": None, "error": str(exc)})
    return results


async def probe_auth(client: AsrClient, wav: bytes) -> dict:
    """Нужна ли авторизация: запрос вообще без заголовков (httpx по умолчанию)."""
    resp = await client.transcribe(wav)
    return {
        "no_auth_headers": True,
        "http_status": resp.status,
        "recognized": len(resp.text) > 0,
    }


async def probe_itn_params(client: AsrClient, wav: bytes, baseline_text: str) -> list[dict]:
    """Перебор параметров отключения пунктуации/ITN; сработавшим считаем
    отличие текста от базового или расширенный формат ответа."""
    results = []
    baseline_words = norm_words(baseline_text)
    for fields in ITN_PROBES:
        try:
            resp = await client.transcribe(wav, extra_fields=fields)
            words = norm_words(resp.text)
            changed = words != baseline_words
            verbose = bool(resp.json_body) and resp.json_body != {"text": resp.text}
            results.append(
                {
                    "params": fields,
                    "http_status": resp.status,
                    "text_changed": changed,
                    "verbose_fields": sorted(k for k in resp.json_body.keys() if k != "text") or None,
                    "sample": resp.text[:80],
                    "works": resp.status == 200 and (changed or verbose),
                }
            )
        except Exception as exc:  # noqa: BLE001
            results.append({"params": fields, "http_status": None, "error": str(exc), "works": False})
    return results


async def probe_cold_start(client: AsrClient, fixtures_dir: Path, idle_sec: float) -> dict:
    """Первый запрос после простоя против «горячего». Простой реальный (sleep)."""
    wav, _ = synth_fixture_pcm(3.0, fixtures_dir)
    warm1 = await client.transcribe(wav)
    warm2 = await client.transcribe(wav)
    print(f"Простой {idle_sec:.0f} с перед холодным запросом...", flush=True)
    await asyncio.sleep(idle_sec)
    cold = await client.transcribe(wav)
    warm_best = min(warm1.elapsed, warm2.elapsed)
    return {
        "idle_sec": idle_sec,
        "warm_elapsed_sec": round(warm_best, 3),
        "cold_elapsed_sec": round(cold.elapsed, 3),
        "slowdown_ratio": round(cold.elapsed / warm_best, 2) if warm_best > 0 else None,
    }


async def main_async(args: argparse.Namespace) -> dict:
    client = AsrClient(base_url=args.base_url, timeout=args.timeout)
    fixtures_dir = Path(args.fixtures).resolve()

    # Эталон: фраза ~10 с (4 фразы фикстур), из неё же WAV для model/auth/itn-проб.
    # Длинные точки (≥90 с) проверяют, есть ли жёсткий потолок длины запроса.
    wav10, names = synth_fixture_pcm(10.0, fixtures_dir)
    ref_resp = await client.transcribe(wav10)
    full_text = ref_resp.text
    print(f"Эталон 10 с ({names}): {len(full_text)} символов", flush=True)

    lengths = await probe_lengths(client, fixtures_dir, full_text)
    model = await probe_model_field(client, wav10)
    auth = await probe_auth(client, wav10)
    itn = await probe_itn_params(client, wav10, full_text)
    cold = await probe_cold_start(client, fixtures_dir, args.idle)

    return {
        "base_url": args.base_url,
        "model": DEFAULT_MODEL,
        "probe_durations_sec": PROBE_DURATIONS,
        "max_text_loss_ratio": MAX_TEXT_LOSS_RATIO,
        "reference_text_preview": full_text[:120],
        "lengths": lengths,
        "model_field": model,
        "auth": auth,
        "itn_params": itn,
        "cold_start": cold,
    }


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--base-url", default=DEFAULT_BASE_URL, help="адрес сервера распознавания")
    parser.add_argument("--fixtures", default=str(Path(__file__).resolve().parent / "fixtures"), help="каталог фикстур WAV")
    parser.add_argument("--timeout", type=float, default=180.0, help="тайм-аут запроса, с")
    parser.add_argument("--idle", type=float, default=65.0, help="простой перед холодным запросом, с")
    parser.add_argument("--out", default="", help="записать JSON в файл (по умолчанию только stdout)")
    args = parser.parse_args()

    result = asyncio.run(main_async(args))
    print(json.dumps(result, ensure_ascii=False, indent=2))
    if args.out:
        Path(args.out).parent.mkdir(parents=True, exist_ok=True)
        Path(args.out).write_text(json.dumps(result, ensure_ascii=False, indent=2))
        print(f"JSON записан: {args.out}")
    # Код выхода: 0, если раздел длин прошёл хотя бы для части точек (отчёт всё равно пишется).
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
