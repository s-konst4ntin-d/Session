#!/usr/bin/env bash
# Синтез фикстур через piper-tts (см. make_fixtures.py).
# Требование: piper-tts уже установлен внутри контейнера py
# (uv pip install piper-tts + системные libsndfile1, curl).
# Запуск из корня проекта:
#   docker compose -f compose.dev.yml run --rm py bash /work/bench/synth_fixtures.sh \
#     /work/bench/fixtures /work/bench/fixtures/_phrases.json
set -e
cd /work
uv venv --quiet /tmp/venv
uv pip install --quiet --python /tmp/venv/bin/python piper-tts
mkdir -p /tmp/piper
MODEL_URL="https://huggingface.co/rhasspy/piper-voices/resolve/v1.0.0/ru/ru_RU/ruslan/medium/ru_RU-ruslan-medium.onnx"
if [ ! -s /tmp/piper/ru_RU-ruslan-medium.onnx ]; then
  curl -sL -o /tmp/piper/ru_RU-ruslan-medium.onnx "$MODEL_URL"
  curl -sL -o /tmp/piper/ru_RU-ruslan-medium.onnx.json "$MODEL_URL.json"
fi
python3 - "$@" <<'PY'
import json, subprocess, sys, wave
from pathlib import Path

out = Path(sys.argv[1])
phrases = json.loads(Path(sys.argv[2]).read_text())

def dur(p):
    with wave.open(str(p)) as w:
        return w.getnframes() / w.getframerate()

for i, text in enumerate(phrases):
    wav = out / f"phrase_{i:02d}.wav"
    if wav.exists() and wav.stat().st_size > 1000:
        print(f"skip\t{i}\t{dur(wav):.3f}\t{text}")
        continue
    subprocess.run(
        ["/tmp/venv/bin/python", "-m", "piper", "-m", "/tmp/piper/ru_RU-ruslan-medium.onnx",
         "-f", str(wav), "--length-scale", "1.15", "--sentence-silence", "0.25"],
        input=text.encode(), check=True,
        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
    )
    print(f"ok\t{i}\t{dur(wav):.3f}\t{text}")
PY
