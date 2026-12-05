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
  - **Game** — Qwen2.5-Coder-3B-Instruct: принятие решений в Minecraft поStructured-состоянию от мода.
- 🎮 **Игровой мост**: HTTP-слушатель на `localhost:8080` принимает «зрение» и состояние игры от мода Minecraft и отправляет обратно действия (Move, Mine, Place, Craft, Attack, UseItem, Wait).
- ⚙️ **Исполнение PowerShell-скриптов** с валидацией через `SafetyService` (белый список символов / чёрный список команд).
- 💾 **Память**: долговременные факты в `long_term_memory.json` рядом с исполняемым файлом.
- 🖼️ **Аватар с состояниями**: Idle / Listening / Thinking / Talking / Gaming / Error + визуализатор аудио.
- 📌 **Системный трей**, Fluent-интерфейс на [WPF-UI](https://github.com/lepoco/wpfui), посессионные файловые логи в `Logs/`.
- 🖥️ **Детект железа**: авто-выгрузка слоёв LLM на GPU (OpenCL, тестировалось на RX 590 8GB) либо принудительный CPU-режим.

## Структура репозитория

```
YuiAssistant/
├── YuiAssistant.slnx            # Solution (новый XML-формат)
├── README.md
├── LICENSE                      # PolyForm Noncommercial 1.0.0
├── docs/
│   ├── ARCHITECTURE.md          # устройство и потоки данных
│   └── MODELS.md                # где взять модели и куда положить
└── src/
    └── YuiAssistant/
        ├── YuiAssistant.csproj
        ├── App.xaml(.cs)        # точка входа, DI-контейнер, конфигурация
        ├── Interfaces/          # контракты сервисов
        ├── Models/              # DTO и enum'ы (состояния, действия, настройки)
        ├── Core/                # бизнес-логика
        │   ├── Brain/           # Chat- и Game-мозги (LLamaSharp)
        │   ├── Orchestrator/    # очередь задач, переключение мозгов
        │   ├── Executor/        # исполнение PowerShell
        │   ├── Safety/          # валидация скриптов
        │   ├── Memory/          # долговременная память
        │   ├── Hardware/        # детект GPU/CPU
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
- Микрофон; ~4 ГБ RAM минимум, GPU с OpenCL опционально
- Для игрового режима — клиент Minecraft с модом-мостом (в этот репозиторий не входит)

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
| `Llm` | `ContextSize`, `BatchSize` | 2048 / 2048 | параметры инференса |
| `Voice` | `VoskModelPath`, `WhisperModelPath`, `SherpaTtsModelPath` | `ModelsData/…` | пути к голосовым моделям |
| `Voice` | `VadRmsThreshold`, `VadZeroCrossingThreshold` | 0.02 / 150 | чувствительность VAD |
| `Game` | `HttpPort` | 8080 | порт моста с модом Minecraft |
| `Game` | `StateUpdateIntervalMs` | 5000 | период обновления состояния игры |
| `Hardware` | `GpuLayerCount` | 20 | сколько слоёв LLM выгружать на GPU |
| `Hardware` | `ForceCpu` | `true` | принудительный CPU-режим |

## Документация

- [Архитектура](docs/ARCHITECTURE.md) — слои, DI, поток «голос → мозг → действие».
- [Модели](docs/MODELS.md) — что уже в комплекте, что скачать, лицензии моделей.

## Лицензия

Проект распространяется под **[PolyForm Noncommercial License 1.0.0](LICENSE)**:
можно использовать, изменять и распространять в любых **некоммерческих** целях
(личные проекты, хобби, исследования, обучение, благотворительные и государственные организации).
Коммерческое использование требует отдельного разрешения правообладателя.

ML-модели в `ModelsData/` и NuGet-зависимости имеют собственные лицензии — см. [docs/MODELS.md](docs/MODELS.md).

