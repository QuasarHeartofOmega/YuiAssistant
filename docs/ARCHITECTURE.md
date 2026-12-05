# Архитектура

## Слои

```
UI (WPF, WPF-UI, MVVM)
 └── MainViewModel ── команды, чат, состояние аватара
Services (периферия)
 ├── VoiceService        микрофон → VAD → Vosk → Whisper (wake-word) → текст; TTS sherpa-onnx
 ├── GameControlService  HttpListener localhost:8080 ⇄ мод Minecraft (GameVisionDto / SmartStateDto / GameActionDto)
 ├── AvatarService       Idle / Listening / Thinking / Talking / Gaming / Error
 └── TrayService         иконка в трее, выход
Core (бизнес-логика)
 ├── OrchestratorService очередь задач с приоритетами (Low/Normal/Preemptive), горячая замена мозга
 ├── BrainService        Chat-мозг  (Qwen2.5-1.5B, LLamaSharp)
 ├── GameBrainService    Game-мозг  (Qwen2.5-Coder-3B, LLamaSharp)
 ├── ExecutorService     исполнение PowerShell (Microsoft.PowerShell.SDK)
 ├── SafetyService       валидация скриптов перед исполнением
 ├── MemoryService       факты → long_term_memory.json (рядом с exe)
 ├── HardwareDetectionService  выбор GPU (OpenCL) / CPU, число слоёв
 └── CustomFileLoggerProvider  один лог-файл на сессию в Logs/
Models / Interfaces      DTO, enum'ы и контракты для DI
```

Все сервисы регистрируются в `App.xaml.cs` (`Microsoft.Extensions.DependencyInjection`),
конфигурация — `Config/appsettings.json` → `AppSettings` (`IOptions`).

## Основной поток (голосовой режим)

1. `VoiceService` постоянно слушает микрофон (NAudio), VAD отсекает тишину по RMS и zero-crossing.
2. Vosk распознаёт поток; при обнаружении «юя» / «юи» / «yui» Whisper перепроверяет ключевую фразу.
3. Текст команды попадает в `OrchestratorService` → активный мозг (`BrainService`).
4. Ответ озвучивается через sherpa-onnx (Piper VITS); при необходимости мозг возвращает PowerShell-скрипт,
   который проходит `SafetyService` и исполняется `ExecutorService`.
5. Состояния аватара и лог обновляются на каждом шаге.

## Игровой режим

1. Мод Minecraft шлёт POST'ы с «зрением» (`GameVisionDto`) и компактным состоянием (`SmartStateDto`)
   на `http://localhost:8080/`.
2. `OrchestratorService` выгружает Chat-мозг и загружает Game-мозг (семафор `_swapGate` защищает переключение).
3. `GameBrainService` возвращает `GameActionDto` (Move / Mine / Place / Craft / Attack / UseItem / Wait),
   `GameControlService` отправляет его обратно в мод.

## Замечания

- Инференс полностью локальный; GPU-ускорение — через `LLamaSharp.Backend.OpenCL` (`Hardware:GpuLayerCount`,
  `Hardware:ForceCpu`).
- Логи — `Logs/` в выходном каталоге, новый файл на каждую сессию.
- Долговременная память — `long_term_memory.json` в выходном каталоге.
