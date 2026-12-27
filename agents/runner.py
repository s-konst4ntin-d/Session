#!/usr/bin/env python3
"""Запуск ролевых сессий Session через демон Paseo. Ключей здесь нет.

Использование (из корня репозитория на сервере):
  python3 agents/runner.py start <role> --task tasks/01_bench_asr.md --wave wave-0 [--note "..."] [--dry-run]
  python3 agents/runner.py wait|logs|inspect|stop <id>
  python3 agents/runner.py send <id> "сообщение"
"""
import argparse
import datetime
import json
import os
import pathlib
import subprocess
import sys

AGENTS_DIR = pathlib.Path(__file__).resolve().parent
ROOT = AGENTS_DIR.parent
PASEO_BIN = "/home/user/.local/bin/paseo"


def load_config():
    return json.loads((AGENTS_DIR / "agents.json").read_text(encoding="utf-8"))


def paseo(config, *args):
    env = dict(os.environ)
    env["PATH"] = "/home/user/.local/bin:" + env.get("PATH", "")
    env["PASEO_HOME"] = "/home/user/.paseo"
    cmd = [PASEO_BIN, "--host", config["paseo_host"], *args]
    return subprocess.run(cmd, env=env, capture_output=True, text=True)


def build_prompt(role, task_path, wave, note):
    parts = [
        (AGENTS_DIR / "AGENTS.md").read_text(encoding="utf-8"),
        (AGENTS_DIR / "roles" / f"{role}.md").read_text(encoding="utf-8"),
        task_path.read_text(encoding="utf-8"),
        f"Корень проекта: {ROOT}",
        f"Утверждённая волна: {wave}",
    ]
    if note:
        parts.append("Дополнительно от координатора:\n" + note)
    return "\n\n---\n\n".join(parts)


def task_in_wave(waves, wave, task):
    listed = waves.get(wave, {}).get("tasks", [])
    return any((ROOT / item).resolve() == task for item in listed)


def cmd_start(args, config):
    waves = json.loads((AGENTS_DIR / "state" / "waves.json").read_text(encoding="utf-8"))
    if not waves.get(args.wave, {}).get("approved"):
        sys.exit(f"Волна {args.wave} не утверждена пользователем (agents/state/waves.json).")
    if args.role not in config["roles"]:
        sys.exit(f"Неизвестная роль: {args.role}. Доступны: {', '.join(config['roles'])}")
    task = pathlib.Path(args.task).resolve()
    if not task.is_relative_to(ROOT / "tasks") or not task.is_file():
        sys.exit("Задание должно быть существующим файлом в tasks/.")
    if not task_in_wave(waves, args.wave, task):
        sys.exit(f"Задание {task.name} не входит в волну {args.wave} (agents/state/waves.json).")

    prompt = build_prompt(args.role, task, args.wave, args.note)
    provider = config["roles"][args.role]["provider"]
    title = f"{config['title_prefix']}/{args.role}/{task.stem}"
    run_args = [
        "run",
        "--provider", provider,
        "--cwd", config["project"],
        "--title", title,
        "--label", f"role={args.role}",
        "--label", f"task={task.stem}",
        "--label", f"wave={args.wave}",
        "--background", "--json",
        prompt,
    ]
    if args.dry_run:
        print(f"[dry-run] provider={provider} title={title} prompt_chars={len(prompt)}")
        return subprocess.CompletedProcess(run_args, 0, "", "")

    result = paseo(config, *run_args)
    if result.returncode == 0:
        try:
            output = json.loads(result.stdout[result.stdout.index("{"):])
        except (ValueError, json.JSONDecodeError):
            sys.exit("Не удалось прочитать ID сессии. Проверьте Paseo перед повторным запуском:\n" + result.stdout)
        reports = AGENTS_DIR / "reports"
        reports.mkdir(exist_ok=True)
        record = {
            "role": args.role,
            "task": task.name,
            "wave": args.wave,
            "provider": provider,
            "started_at": datetime.datetime.now(datetime.timezone.utc).isoformat(),
            **output,
        }
        (reports / f"{output['agentId']}.json").write_text(
            json.dumps(record, ensure_ascii=False, indent=2), encoding="utf-8"
        )
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = parser.add_subparsers(dest="command", required=True)

    start = sub.add_parser("start")
    start.add_argument("role")
    start.add_argument("--task", required=True)
    start.add_argument("--wave", required=True)
    start.add_argument("--note", default="")
    start.add_argument("--dry-run", action="store_true", help="проверить параметры, не запуская сессию")

    for name in ("wait", "logs", "inspect", "stop"):
        p = sub.add_parser(name)
        p.add_argument("id")

    send = sub.add_parser("send")
    send.add_argument("id")
    send.add_argument("message")

    args = parser.parse_args()
    config = load_config()

    if args.command == "start":
        result = cmd_start(args, config)
    elif args.command == "send":
        result = paseo(config, "send", args.id, args.message)
    elif args.command == "wait":
        result = paseo(config, "wait", args.id, "--timeout", "7200")
    else:
        result = paseo(config, args.command, args.id)

    print(result.stdout, end="")
    print(result.stderr, end="", file=sys.stderr)
    return result.returncode


if __name__ == "__main__":
    sys.exit(main())
