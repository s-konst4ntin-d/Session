"""asr_wer.py — WER/CER по манифесту (PLAN.md «Этап 0 → Живой звук»).

Манифест: data/wer/manifest.tsv, строки «путь_wav<TAB>эталонный текст»
(пути относительно каталога манифеста). Нормализация текста — в asr_text.py;
отдельно считаются метрики по токенам с числами и латиницей. Без манифеста
скрипт сообщает, что данных нет, и завершается с кодом 0.

Запуск:
  docker compose -f compose.dev.yml run --rm py uv run --group bench python ../bench/asr_wer.py
"""

from __future__ import annotations

import argparse
import asyncio
import json
import sys
from dataclasses import dataclass
from pathlib import Path

import jiwer

sys.path.insert(0, str(Path(__file__).resolve().parent))
from asr_common import AsrClient, DEFAULT_BASE_URL  # noqa: E402
from asr_text import latin_tokens, normalize_text, number_tokens  # noqa: E402

DEFAULT_MANIFEST = Path(__file__).resolve().parent.parent / "data" / "wer" / "manifest.tsv"
# Внутри контейнера py рабочий каталог /work/server, но репозиторий смонтирован в /work —
# ищем манифест от корня репозитория.
if not DEFAULT_MANIFEST.exists():
    DEFAULT_MANIFEST = Path("/work/data/wer/manifest.tsv")


@dataclass
class Sample:
    wav: Path
    reference: str


@dataclass
class RecognizedSample:
    channel: str
    reference_raw: str
    hypothesis_raw: str


def channel_for_wav(wav: Path) -> str:
    """Канал по префиксу имени файла: r_ — собеседник, m_ — пользователь."""
    if wav.name.startswith("r_"):
        return "remote"
    if wav.name.startswith("m_"):
        return "mic"
    return "other"


def _metrics(recognized: list[RecognizedSample], errors: int) -> dict:
    if not recognized:
        return {
            "samples": 0,
            "errors": errors,
            "wer": None,
            "cer": None,
            "numbers": None,
            "latin": None,
        }
    references_raw = [item.reference_raw for item in recognized]
    hypotheses_raw = [item.hypothesis_raw for item in recognized]
    joined_ref = " ".join(normalize_text(text) for text in references_raw)
    joined_hyp = " ".join(normalize_text(text) for text in hypotheses_raw)
    return {
        "samples": len(recognized),
        "errors": errors,
        "wer": jiwer.wer(joined_ref, joined_hyp),
        "cer": _cer(joined_ref, joined_hyp),
        "numbers": _subset_metrics(references_raw, hypotheses_raw, number_tokens),
        "latin": _subset_metrics(references_raw, hypotheses_raw, latin_tokens),
    }


def load_manifest(manifest: Path) -> list[Sample]:
    samples = []
    for line in manifest.read_text(encoding="utf-8").splitlines():
        line = line.strip()
        if not line or line.startswith("#"):
            continue
        path_str, _, ref = line.partition("\t")
        wav = (manifest.parent / path_str).resolve()
        if not wav.exists():
            print(f"Предупреждение: файл не найден, строка пропущена: {wav}", file=sys.stderr)
            continue
        samples.append(Sample(wav, ref))
    return samples


def _cer(ref: str, hyp: str) -> float:
    return jiwer.cer(ref, hyp)


def _subset_metrics(references_raw: list[str], hypotheses_raw: list[str], extract) -> dict | None:
    """Метрики по подмножеству токенов (числа/латиница) из исходных строк.

    `extract` работает с исходным текстом (до normalize_text), поэтому
    «15:30» не слипается в «1530», а «3,5» не превращается в «35».
    WER считается по выровненной последовательности токенов (через jiwer.wer).
    """
    pairs = [(r, h) for r, h in zip(references_raw, hypotheses_raw) if extract(r) or extract(h)]
    if not pairs:
        return None
    refs = [extract(r) for r, _ in pairs]
    hyps = [extract(h) for _, h in pairs]
    flat_ref = [w for words in refs for w in words]
    flat_hyp = [w for words in hyps for w in words]
    joined_ref = " ".join(flat_ref)
    joined_hyp = " ".join(flat_hyp)
    wer = jiwer.wer(joined_ref, joined_hyp) if flat_ref else None
    return {
        "samples": len(pairs),
        "tokens": len(flat_ref),
        "wer": wer,
    }


async def main_async(args: argparse.Namespace) -> dict | None:
    manifest = Path(args.manifest).resolve()
    if not manifest.exists():
        print(f"Манифест не найден: {manifest}")
        print("Данных для WER пока нет — положите записи в data/wer/ и составьте manifest.tsv.")
        return None
    samples = load_manifest(manifest)
    if not samples:
        print(f"Манифест {manifest} не содержит валидных строк.")
        return None

    client = AsrClient(base_url=args.base_url, timeout=args.timeout)
    recognized: list[RecognizedSample] = []
    channel_errors = {"remote": 0, "mic": 0, "other": 0}
    errors = 0
    for i, sample in enumerate(samples):
        wav_bytes = sample.wav.read_bytes()
        try:
            resp = await client.transcribe(wav_bytes)
        except Exception as exc:  # noqa: BLE001
            print(f"Ошибка распознавания {sample.wav.name}: {exc}", file=sys.stderr)
            errors += 1
            channel_errors[channel_for_wav(sample.wav)] += 1
            continue
        if resp.status != 200:
            print(f"HTTP {resp.status} для {sample.wav.name}", file=sys.stderr)
            errors += 1
            channel_errors[channel_for_wav(sample.wav)] += 1
            continue
        recognized.append(
            RecognizedSample(channel_for_wav(sample.wav), sample.reference, resp.text)
        )
        print(f"[{i + 1}/{len(samples)}] {sample.wav.name}: {len(resp.text)} символов", flush=True)

    result = {"manifest": str(manifest), "channels": {}}
    result.update(_metrics(recognized, errors))
    for channel in ("remote", "mic"):
        channel_samples = [item for item in recognized if item.channel == channel]
        result["channels"][channel] = _metrics(channel_samples, channel_errors[channel])
    return result


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--base-url", default=DEFAULT_BASE_URL, help="адрес сервера распознавания")
    parser.add_argument("--manifest", default=str(DEFAULT_MANIFEST), help="путь к manifest.tsv")
    parser.add_argument("--timeout", type=float, default=180.0, help="тайм-аут запроса, с")
    parser.add_argument("--out", default="", help="записать JSON в файл")
    args = parser.parse_args()

    result = asyncio.run(main_async(args))
    print(json.dumps(result, ensure_ascii=False, indent=2))
    if result and args.out:
        Path(args.out).parent.mkdir(parents=True, exist_ok=True)
        Path(args.out).write_text(json.dumps(result, ensure_ascii=False, indent=2))
        print(f"JSON записан: {args.out}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
