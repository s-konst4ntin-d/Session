# Задача 03. Пробник захвата звука для Windows

Роль: `csharp-dev`. Зависимости: нет. Волна: wave-0.

## Цель
Небольшая Windows-утилита, которой пользователь проверит самый неопределённый пункт плана — захват звука конкретного процесса (Telegram Desktop, Zoom, браузер) отдельно от микрофона — и запишет живые звонки для замеров качества распознавания (задача 01, `asr_wer.py`).

## Прочитать перед началом
`PLAN.md`: «Этап 0 → Захват звука», «Этап 1 → Windows-приложение». Пример Microsoft: ApplicationLoopback (`ActivateAudioInterfaceAsync` с `VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK`, `AUDIOCLIENT_ACTIVATION_PARAMS`, режим `PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE`).

## Что сделать
1. `client/Session.Client.sln` и проекты:
   - `client/src/Session.Client.Core` (`net10.0`): ресемплер в 16 кГц mono PCM16 из float/PCM произвольной частоты и числа каналов, измеритель уровня (RMS/peak, dBFS), запись WAV-заголовка.
   - `client/src/Session.Client.Windows` (`net10.0-windows`): захват микрофона (WASAPI) и захват процесса через process loopback; перечисление процессов, у которых есть аудиосессии.
   - `client/tools/CaptureProbe` (`net10.0-windows`, консольное приложение): выбор микрофона и процесса из списка, индикаторы уровней двух каналов в консоли, запись двух WAV-файлов 16 кГц mono (`mic_*.wav`, `remote_*.wav`) в папку рядом с exe; режимы `--list`, `--record <секунды>`.
   - `client/tests/Session.Client.Tests` (`net10.0`, xUnit): тесты Core.
2. Тесты Core: ресемплинг 48 кГц stereo float → 16 кГц mono PCM16 (длительность и амплитуда синуса 1 кГц сохраняются в допуске), 44,1 кГц → 16 кГц, корректность WAV-заголовка, уровни тишины/полной шкалы.
3. Публикация `CaptureProbe` в `client/dist/CaptureProbe/` (`win-x64`, framework-dependent); каталог `dist/` не коммитится.
4. В отчёте — пошаговый чек-лист для пользователя:
   - установка .NET 10 Desktop Runtime (ссылка на официальную страницу загрузки);
   - сценарии: Telegram Desktop, Zoom, браузерный звонок; музыка в соседней вкладке браузера при выборе браузера; посторонний процесс (плеер) при выборе Telegram; проверка, что в `remote` нет голоса пользователя, а в `mic` нет голоса собеседника (в гарнитуре);
   - как записать 30–60 минут звонков для замеров и куда положить файлы на сервере (`~/projects/Session/data/wer/`), как сделать `manifest.tsv`;
   - таблица для заполнения результатов (сценарий — что слышно в remote — посторонние звуки — вывод).

## Критерии готовности
- `docker compose -f compose.dev.yml run --rm dotnet dotnet build Session.Client.sln -p:EnableWindowsTargeting=true` — без ошибок.
- `dotnet test` по проекту тестов — зелёный, тесты из п. 2 присутствуют.
- `dotnet publish` `CaptureProbe` для `win-x64` проходит.
- P/Invoke/COM-код: ресурсы освобождаются, ошибки активации выводятся понятным сообщением (например, Windows старее 10 2004 / build 20348 не поддерживает process loopback).
- Чек-лист для пользователя полный и выполнимый без знания кода.
