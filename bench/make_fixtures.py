"""Генерация тестовых фикстур речи через Piper TTS (ru_RU ruslan).

Подпункт плана: tasks/01 п.6 — «Фикстуры: 10–15 коротких русских фраз
(вопросы, числа/даты/время, английские термины), синтезированных любым
доступным в контейнере TTS». Запускать из контейнера py:
  docker compose -f compose.dev.yml run --rm py uv run --group bench python ../bench/make_fixtures.py
Синтез выполняется в одноразовом контейнере с piper (модель ru_RU-ruslan-medium,
~63 МБ, кэшируется в /tmp/piper внутри запуска); WAV-фразы кладутся в
bench/fixtures/ и являются единственными артефактами для git (≤ 5 МБ).

Одноразовый образ не кэшируется докером; повторные перегенерации тянут
зависимости заново — поэтому перегенерировать только при изменении PHRASES.
"""

from __future__ import annotations

import argparse
import json
import re
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
FIXTURES_DIR = HERE / "fixtures"
# Имя файла = индекс фразы в этом списке. Менять список можно, только добавляя
# фразы в конец: иначе сломаются склейки в asr_probe/asr_latency.
PHRASES: list[str] = [
    # вопросы
    "скажите пожалуйста когда будет готово",
    "вы можете повторить ещё раз",
    "какой у вас вопрос",
    "вы меня слышите хорошо",
    "во сколько удобно созвониться",
    # числа / даты / время
    "двадцать пятое число подходит вам",
    "встреча назначена на пятнадцать тридцать",
    "стоимость будет сто пятьдесят тысяч рублей",
    "дедлайн двадцать восьмое декабря",
    "звонок начнётся в девять утра",
    # английские термины и названия
    "мы используем PostgreSQL и ClickHouse",
    "проверьте конфигурацию в Kubernetes",
    "запрос выполняется через TCP/IP",
    "пересоберите образ в Docker",
    # прочее
    "давайте обсудим условия договора",
    "я отправлю вам письмо после встречи",
]

PIPER_IMAGE = "ghcr.io/astral-sh/uv:python3.12-bookworm"
MODEL_URL = (
    "https://huggingface.co/rhasspy/piper-voices/resolve/v1.0.0/"
    "ru/ru_RU/ruslan/medium/ru_RU-ruslan-medium.onnx"
)
CONFIG_URL = MODEL_URL + ".json"

# Контейнер-синтезатор: ставит piper-tts и системные библиотеки, синтезирует
# все фразы в /out за один запуск (образ одноразовый, экономим на установках).
def fixture_files(fixtures_dir: Path = FIXTURES_DIR) -> list[Path]:
    """Файлы phrase_XX.wav в порядке индексов."""
    files = sorted(fixtures_dir.glob("phrase_*.wav"))
    return [f for f in files if re.fullmatch(r"phrase_\d{2}\.wav", f.name)]


def load_phrases() -> list[str]:
    """Фразы, для которых есть файлы фикстур (по индексам файлов)."""
    files = fixture_files()
    return [PHRASES[int(f.stem.split("_")[1])] for f in files]


def main() -> int:
    parser = argparse.ArgumentParser(
        description=__doc__,
        formatter_class=argparse.RawDescriptionHelpFormatter,
    )
    parser.add_argument(
        "--print-cmd",
        action="store_true",
        help="только вывести команду синтеза, не записывать файлы",
    )
    args = parser.parse_args()

    # Синтез требует установленного piper-tts внутри контейнера py
    # (pip install piper-tts + системные libsndfile1, curl). На хост ничего
    # не устанавливать — всё окружение уже в Docker. Скрипт synth_fixtures.sh
    # выполняется внутри контейнера py:
    command = (
        "docker compose -f compose.dev.yml run --rm py bash /work/bench/synth_fixtures.sh "
        "/work/bench/fixtures /work/bench/fixtures/_phrases.json"
    )
    if args.print_cmd:
        print(command)
        return 0

    FIXTURES_DIR.mkdir(parents=True, exist_ok=True)
    phrases_file = FIXTURES_DIR / "_phrases.json"
    phrases_file.write_text(__import__("json").dumps(PHRASES, ensure_ascii=False))
    print(f"Команда синтеза (выполняется из корня проекта):\n  {command}", file=sys.stderr)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
