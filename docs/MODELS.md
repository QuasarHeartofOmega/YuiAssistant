# Модели YuiAssistant

Все модели лежат в `src/YuiAssistant/ModelsData/` и при сборке копируются в выходной каталог
(`CopyToOutputDirectory` в `.csproj`). Пути настраиваются в `Config/appsettings.json`.

## Что нужно скачать вручную

В репозитории для двух LLM лежат **пустые файлы-заглушки (0 байт)** — их нужно заменить настоящими GGUF:

| Файл | Назначение | Где взять |
|---|---|---|
| `qwen2.5-1.5b-instruct-q4_k_m.gguf` (~1.0 ГБ) | Chat-мозг: диалог и команды | [Qwen/Qwen2.5-1.5B-Instruct-GGUF](https://huggingface.co/Qwen/Qwen2.5-1.5B-Instruct-GGUF/tree/main) → файл `qwen2.5-1.5b-instruct-q4_k_m.gguf` |
| `qwen2.5-coder-3b-instruct-q4_k_m.gguf` (~1.9 ГБ) | Game-мозг: решения для Minecraft | [Qwen/Qwen2.5-Coder-3B-Instruct-GGUF](https://huggingface.co/Qwen/Qwen2.5-Coder-3B-Instruct-GGUF/tree/main) → файл `qwen2.5-coder-3b-instruct-q4_k_m.gguf` |

Скачанные файлы положите в `src/YuiAssistant/ModelsData/`, заменив заглушки. Имена должны совпадать
(или поправьте `Llm:ChatModelPath` / `Llm:GameModelPath` в `appsettings.json`).

## Что уже в комплекте

| Каталог / файл | Назначение | Источник | Лицензия |
|---|---|---|---|
| `vosk-model-small-ru/` | потоковое распознавание речи (wake-word) | [Vosk models](https://alphacephei.com/vosk/models) (small-ru) | Apache-2.0 |
| `ggml-tiny.bin` | Whisper tiny — перепроверка wake-word | [ggerganov/whisper.cpp](https://huggingface.co/ggerganov/whisper.cpp/tree/main) | MIT (модель OpenAI Whisper — MIT) |
| `vits-piper-ru_RU-denis-medium/` | синтез речи (sherpa-onnx / Piper) | [rhasspy/piper-voices](https://huggingface.co/rhasspy/piper-voices/tree/main/ru/ru_RU/denis/medium) | MIT (Piper), у голоса — своя лицензия, см. карточку |

## Piper TTS: нужен espeak-ng-data

Голос `ru_RU-denis` — фонемный: sherpa-onnx превращает текст в фонемы через espeak-ng.
В репозитории лежат только `model.onnx` и `tokens.txt`; каталог `espeak-ng-data/`
нужно добавить вручную:

1. Скачайте архив `vits-piper-ru_RU-denis-medium.tar.bz2` со страницы
   [sherpa-onnx TTS models](https://github.com/k2-fsa/sherpa-onnx/releases/tag/tts-models).
2. Распакуйте из него папку `espeak-ng-data/` в
   `src/YuiAssistant/ModelsData/vits-piper-ru_RU-denis-medium/`.

Без этого каталога приложение автоматически использует `System.Speech`
(роботизированный голос) и пишет предупреждение в лог. Скорость речи Piper
настраивается через `Voice:TtsSpeed` в `appsettings.json`.

## Опция: более крупная chat-модель

1.5B слаба в русском (PLAN.md п.7). Если память позволяет, скачайте
`qwen2.5-3b-instruct-q4_k_m.gguf` (~1.9 ГБ) из
[Qwen/Qwen2.5-3B-Instruct-GGUF](https://huggingface.co/Qwen/Qwen2.5-3B-Instruct-GGUF/tree/main),
положите в `ModelsData/` и укажите путь в `Llm:ChatModelPath`. Планировщик нагрузки
сам подберёт слои и контекст под бюджет памяти.

## Семантическая память: embedding-модель (опционально)

Для смыслового поиска по долговременной памяти (PLAN.md п.10) используется
`multilingual-e5-small` (~121 МБ в q4_k, хорошо понимает русский):

1. Скачайте `multilingual-e5-small-q4_k.gguf` из
   [cstr/multilingual-e5-small-GGUF](https://huggingface.co/cstr/multilingual-e5-small-GGUF/tree/main).
2. Положите в `src/YuiAssistant/ModelsData/`, заменив 0-байтную заглушку.

Без модели память работает в fallback-режиме по ключевым словам — приложение
не падает, в логе одно предупреждение. Настройки: секция `Memory` в
`appsettings.json` (`EnableSemanticSearch`, `SemanticMinSimilarity`,
`EnableLlmFactExtraction` и др.). Эмбеддинги фактов сохраняются прямо в
`long_term_memory.json` рядом с текстом; при смене модели пересчитываются лениво.

## Лицензии LLM

- **Qwen2.5-1.5B-Instruct** — Apache-2.0.
- **multilingual-e5-small** — MIT (модель Microsoft).
- **Qwen2.5-Coder-3B-Instruct** — модель семейства Qwen2.5 (3B) распространяется под лицензией Qwen Research
  (некоммерческое использование); проверьте актуальные условия на карточке модели перед распространением.

Сам код YuiAssistant — [PolyForm Noncommercial 1.0.0](../LICENSE).
