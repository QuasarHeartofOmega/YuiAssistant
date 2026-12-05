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

## Лицензии LLM

- **Qwen2.5-1.5B-Instruct** — Apache-2.0.
- **Qwen2.5-Coder-3B-Instruct** — модель семейства Qwen2.5 (3B) распространяется под лицензией Qwen Research
  (некоммерческое использование); проверьте актуальные условия на карточке модели перед распространением.

Сам код YuiAssistant — [PolyForm Noncommercial 1.0.0](../LICENSE).
