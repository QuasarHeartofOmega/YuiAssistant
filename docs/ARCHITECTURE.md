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
 ├── Hardware/           разведка железа и планировщик нагрузки (порт из AITradingSystem):
 │   ├── GpuProbe              nvidia-smi/vulkaninfo/WMI + GlobalMemoryStatusEx (RAM)
 │   ├── LlamaNativeLoader     DllImportResolver LLamaSharp; раскладка CPU / cuda12\ / vulkan\
 │   ├── GgmlNative            P/Invoke: llama_log_set, ggml_backend_dev_* (VRAM), gpu_offload
 │   ├── GgufInspector         метаданные GGUF без загрузки весов (слои, KV, размеры тензоров)
 │   └── HardwareDetectionService  выбор бэкенда + бюджет памяти 70/30–50/50 + план загрузки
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

Мост запускается в `App.xaml.cs` (`StartGameBridge`) при старте приложения; JSON-контракт — [MOD-API.md](MOD-API.md).

1. Мод Minecraft шлёт POST'ы с «зрением» (`GameVisionDto`, `/vision`) и компактным состоянием
   (`SmartStateDto`, `/state`) на `http://localhost:8080/`.
2. Каждый `/state` ставит в очередь оркестратора задачу **Low-приоритета** (голосовые команды важнее):
   `SwapToGameAsync` выгружает Chat-мозг и загружает Game-мозг (семафор `_swapGate` защищает переключение).
3. `GameBrainService.DecideActionAsync(vision, state, goal)` возвращает `GameActionDto`
   (Move / Mine / Place / Craft / Attack / UseItem / Wait); `GameControlService` кладёт его в очередь.
4. Мод забирает команду polling'ом `GET /action` (команда одноразовая; нет новой — дежурный `Wait`).

## Бэкенды и бюджет памяти (порт из AITradingSystem)

* **Выбор бэкенда** (`InitializeBackend`, один раз при старте, до первого P/Invoke LLamaSharp):
  `Auto` → CUDA 12 (NVIDIA + драйвер nvcuda) → Vulkan (AMD/Intel + vulkan-1) → CPU.
  Явный выбор (`Hardware:Backend`) уважается, но с фолбэком по цепочке. Каждый кандидат проходит
  пробную загрузку DLL (`NativeLibrary`, без API LLamaSharp) и строгую проверку
  `llama_supports_gpu_offload()` — «тихого» CPU под видом GPU нет. Неудачные пробные хэндлы
  освобождаются до перехода к следующему кандидату.
* **Бюджет 70/30–50/50** (`PlanModelLoad`): свободно ≥ 70% памяти → ассистент занимает 70% свободного,
  иначе (память занята играми/системой) — 50%; минус резерв (`VramReserveMb`/`RamReserveMb`).
  Размеры весов/KV/compute берутся из GGUF-метаданных без загрузки модели. Если в бюджет влезает
  меньше `MinGpuLayers` слоёв — честный CPU-режим. CPU-часть плана отдельно проверяется против бюджета RAM.
* **OOM-деградация** (`LlmLoadHelper`): слои ×0.7 + ctx/2 → слои ×0.49 + ctx=1024 → CPU (GpuLayerCount=0
  на уже загруженной библиотеке). Каждый шаг логируется.
* **Thinking выключен** (`ThinkingPolicy`, `Llm:EnableThinking=false`): `/no_think` в системном промпте
  (Qwen3-style soft switch; Qwen2.5 игнорирует) + вырезание `<think>…</think>` из ответов, включая
  незакрытые блоки. Ускоряет первый осмысленный токен.

## Замечания

- Инференс полностью локальный; GPU-ускорение — CUDA 12 / Vulkan (`LLamaSharp.Backend.Cuda12.Windows`,
  `LLamaSharp.Backend.Vulkan.Windows`, раскладку DLL в вывод делает target `CopyLlamaNativeLibraries` в .csproj).
- Логи — `Logs/` в выходном каталоге, новый файл на каждую сессию.
- Долговременная память — `long_term_memory.json` в выходном каталоге.
