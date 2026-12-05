# YuiAssistant (Юя)

Голосовой AI-ассистент для Windows на **WPF / .NET 8**, полностью локальный: без облаков и API-ключей.
Слушает микрофон, распознаёт русскую речь, думает локальной LLM (Qwen2.5 через LLamaSharp) и отвечает синтезированным голосом.
Умеет переключаться во «второй мозг» для игры в Minecraft через HTTP-мост с игровым модом.

> **Лицензия:** [PolyForm Noncommercial 1.0.0](LICENSE) — свободное использование в некоммерческих целях.

## Возможности

- 🎙️ **Голосовой ввод по wake-word** «Юя» / «Юи» / «Yui»: Vosk (потоковое распознавание) + Whisper (перепроверка ключевой фразы), VAD по RMS/zero-crossing.
- 🗣️ **Русский синтез речи** через sherpa-onnx (Piper VITS, голос `ru_RU-denis`).
- 🧠 **Два «мозга» с горячим переключением** (`OrchestratorService`, очередь с приоритетами):
  - **Chat** — Qwen2.5-1.5B-Instruct: разговоры, команды, PowerShell-автоматизация;
  - **Game** — Qwen2.5-Coder-3B-Instruct: принятие решений в Minecraft по структурированному состоянию от мода.
- 🎮 **Игровой мост**: HTTP-слушатель на `localhost:8080` принимает «зрение» и состояние игры от мода Minecraft и отправляет обратно действия (Move, Mine, Place, Craft, Attack, UseItem, Wait). Контракт для разработчика мода: **[docs/MOD-API.md](docs/MOD-API.md)**.
- ⚡ **Бэкенды llama.cpp: CUDA 12 / Vulkan / CPU** с автовыбором и честным фолбэком (порт реализации из [AITradingSystem](https://github.com/QuasarHeartofOmega/AITradingSystem)): NVIDIA → CUDA, AMD/Intel → Vulkan, иначе CPU; проверка драйверов и пробная загрузка DLL до старта модели.
- 📊 **Бюджет памяти 70/30–50/50**: автоподбор GPU-слоёв и контекста под *свободную* VRAM/RAM (GGUF-метаданные читаются без загрузки весов). Система простаивает — ассистент берёт 70% свободного; память занята играми — 50%, плюс резерв. OOM-ретраи (слои ×0.7, ctx/2) и явный CPU-фолбэк.
- 🚫 **Thinking выключен по умолчанию** (`/no_think` + вырезание `<think>`-блоков, как в AITradingSystem) — быстрый ответ без длинных раздумий; включается `Llm:EnableThinking`.
- ⚙️ **Исполнение PowerShell-скриптов** с валидацией через `SafetyService` (белый список символов / чёрный список команд).
- 💾 **Память**: долговременные факты в `long_term_memory.json`; семантический поиск (multilingual-e5-small, опционально) + фоновая LLM-экстракция фактов; команды «запомни, что…».
- 🖼️ **Аватар с состояниями**: Idle / Listening / Thinking / Talking / Gaming / Error + визуализатор аудио.
- 📌 **Системный трей**, Fluent-интерфейс на [WPF-UI](https://github.com/lepoco/wpfui), посессионные файловые логи в `Logs/`.
- 🖥️ **Детект железа**: nvidia-smi / vulkaninfo / WMI + уточнение VRAM изнутри llama.cpp; учёт лимита аллокаций ~1 ГБ на старых AMD (Polaris/Vega, RX 4xx/5xx).

## Структура репозитория

```
YuiAssistant/
├── YuiAssistant.slnx            # Solution (новый XML-формат)
├── README.md
├── LICENSE                      # PolyForm Noncommercial 1.0.0
├── docs/
│   ├── ARCHITECTURE.md          # устройство и потоки данных
│   ├── MOD-API.md               # JSON-контракт HTTP-моста для мода Minecraft
│   └── MODELS.md                # где взять модели и куда положить
└── src/
    └── YuiAssistant/
        ├── YuiAssistant.csproj
        ├── App.xaml(.cs)        # точка входа, DI-контейнер, игровой мост
        ├── Interfaces/          # контракты сервисов
        ├── Models/              # DTO и enum'ы (состояния, действия, настройки)
        ├── Core/                # бизнес-логика
        │   ├── Brain/           # Chat- и Game-мозги (LLamaSharp), thinking-политика, OOM-ретраи
        │   ├── Orchestrator/    # очередь задач, переключение мозгов
        │   ├── Executor/        # исполнение PowerShell
        │   ├── Safety/          # валидация скриптов
        │   ├── Memory/          # долговременная память
        │   ├── Hardware/        # детект GPU/RAM, бэкенды CUDA/Vulkan/CPU, бюджет памяти
        │   └── Logging/         # файловый логгер
        ├── Services/            # периферия
        │   ├── Voice/           # микрофон, VAD, Vosk/Whisper, TTS
        │   ├── GameControl/     # HTTP-мост с модом Minecraft
        │   ├── Avatar/          # состояния аватара
        │   └── Tray/            # иконка в трее
        ├── UI/                  # окна, контролы, ViewModel, конвертеры
        ├── Config/
        │   └── appsettings.json # настройки (копируется в выходной каталог)
        ├── Assets/              # иконка и спрайты аватара
        └── ModelsData/          # ML-модели (см. docs/MODELS.md)
```

## Требования

- Windows 10/11 x64
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (сборка) — приложение публикуется self-contained
- Микрофон; ~4 ГБ RAM минимум; GPU опционально: NVIDIA (CUDA 12) или AMD/Intel (Vulkan)
- Для игрового режима — клиент Minecraft с модом-мостом (в этот репозиторий не входит, см. [docs/MOD-API.md](docs/MOD-API.md))

## Быстрый старт

1. **Скачайте LLM-модели** — в репозитории лежат пустые заглушки (0 байт), без них ассистент не запустится.
   Подробная инструкция со ссылками: **[docs/MODELS.md](docs/MODELS.md)**.
   Коротко: положите `qwen2.5-1.5b-instruct-q4_k_m.gguf` и `qwen2.5-coder-3b-instruct-q4_k_m.gguf`
   в `src/YuiAssistant/ModelsData/`. Остальные модели (Vosk, Whisper, Piper TTS) уже в репозитории.

2. **Соберите и запустите:**

   ```powershell
   git clone https://github.com/QuasarHeartofOmega/YuiAssistant.git
   cd YuiAssistant
   dotnet run --project src/YuiAssistant
   ```

   Или откройте `YuiAssistant.slnx` в Visual Studio 2022 (17.10+) / Rider.

3. Скажите **«Юя»** и продиктуйте команду. Микрофон можно отключить кнопкой в окне или через трей.

## Конфигурация

Все настройки — в [`src/YuiAssistant/Config/appsettings.json`](src/YuiAssistant/Config/appsettings.json):

| Секция | Параметр | По умолчанию | Назначение |
|---|---|---|---|
| `Llm` | `ChatModelPath` / `GameModelPath` | `ModelsData/…gguf` | пути к GGUF-моделям |
| `Llm` | `ContextSize`, `BatchSize` | 2048 / 512 | параметры инференса (могут урезаться под бюджет памяти) |
| `Llm` | `EnableThinking` | `false` | режим рассуждений модели (выключен ради скорости) |
| `Llm` | `HistoryTokenBudget` | 0 | бюджет истории диалога в токенах (0 = авто от контекста) |
| `Llm` | `MaxResponseTokens` | 256 | лимит токенов в ответе чат-мозга |
| `Llm` | `ChatTemperature` | 0.5 | температура чат-мозга (0.3–0.6 — фактические ответы) |
| `Voice` | `VoskModelPath`, `WhisperModelPath`, `SherpaTtsModelPath` | `ModelsData/…` | пути к голосовым моделям |
| `Voice` | `VadRmsThreshold`, `VadZeroCrossingThreshold` | 0.02 / 150 | чувствительность VAD |
| `Voice` | `TtsSpeed` | 1.0 | скорость речи Piper TTS |
| `Game` | `HttpPort` | 8080 | порт моста с модом Minecraft |
| `Game` | `StateUpdateIntervalMs` | 5000 | период обновления состояния игры |
| `Game` | `Goal` | «Выживай, исследуй…» | текущая цель Game-мозга |
| `Hardware` | `Backend` | `Auto` | `Auto` / `Cpu` / `Cuda12` / `Vulkan` |
| `Hardware` | `ForceCpu` | `false` | принудительный CPU-режим |
| `Hardware` | `AutoFitGpu` | `true` | автоподбор слоёв/контекста под бюджет памяти |
| `Hardware` | `GpuLayerCount` | `-1` | ручное число GPU-слоёв при `AutoFitGpu=false` (-1 = все) |
| `Hardware` | `MemoryShareIdle` / `MemoryShareBusy` | 0.7 / 0.5 | доля свободной VRAM/RAM: 70/30 при простое, 50/50 под нагрузкой |
| `Hardware` | `IdleThreshold` | 0.7 | порог «система простаивает» (доля свободной памяти) |
| `Hardware` | `VramReserveMb` / `RamReserveMb` | 512 / 2048 | резерв памяти сверх доли — под систему и игры |
| `Hardware` | `MinGpuLayers` | 6 | меньше слоёв в бюджет — честный CPU-режим |
| `Hardware` | `LegacyAmdMaxAllocMb` | 1024 | лимит одной аллокации VRAM для legacy AMD (Polaris/Vega) |
| `Hardware` | `Threads` | 0 | потоки CPU-инференса (0 = половина ядер) |
| `Memory` | `EnableSemanticSearch` | `true` | смысловой поиск по фактам (без модели — fallback по словам) |
| `Memory` | `EmbeddingModelPath` | `ModelsData/multilingual-e5-small-q4_k.gguf` | embedding-модель (см. docs/MODELS.md) |
| `Memory` | `SemanticMinSimilarity` | 0.75 | порог cosine-близости для факта в контексте |
| `Memory` | `EnableLlmFactExtraction` | `true` | фоновая LLM-экстракция фактов после ответа |

### Бэкенды GPU при сборке

Нативные DLL llama.cpp раскладываются в вывод: корень — CPU, `cuda12\` — NVIDIA, `vulkan\` — AMD/Intel.
По умолчанию тянутся все (~300 МБ); состав можно урезать:

```powershell
dotnet build -p:LlamaGpuBackends=vulkan   # только AMD/Intel + CPU
dotnet build -p:LlamaGpuBackends=cuda12   # только NVIDIA + CPU
dotnet build -p:LlamaGpuBackends=none     # только CPU (~40 МБ)
dotnet build -p:LlamaCpuAvxLevel=noavx    # очень старый CPU без AVX2
```

Выбор бэкенда в рантайме — `Hardware:Backend` (`Auto`: CUDA → Vulkan → CPU, с проверкой драйверов
и пробной загрузкой DLL). Смена бэкенда требует перезапуска приложения.

## Документация

- [Архитектура](docs/ARCHITECTURE.md) — слои, DI, поток «голос → мозг → действие».
- [API мода Minecraft](docs/MOD-API.md) — JSON-контракт `/vision`, `/state`, `/action`.
- [Модели](docs/MODELS.md) — что уже в комплекте, что скачать, лицензии моделей.

## Лицензия

Проект распространяется под **[PolyForm Noncommercial License 1.0.0](LICENSE)**:
можно использовать, изменять и распространять в любых **некоммерческих** целях
(личные проекты, хобби, исследования, обучение, благотворительные и государственные организации).
Коммерческое использование требует отдельного разрешения правообладателя.

ML-модели в `ModelsData/` и NuGet-зависимости имеют собственные лицензии — см. [docs/MODELS.md](docs/MODELS.md).
