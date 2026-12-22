namespace YuiAssistant.Models;

public class AppSettings
{
    public LlmSettings Llm { get; set; } = new();
    public VoiceSettings Voice { get; set; } = new();
    public GameSettings Game { get; set; } = new();
    public HardwareSettings Hardware { get; set; } = new();
    public MemorySettings Memory { get; set; } = new();
}

public class LlmSettings
{
    public string ChatModelPath { get; set; } = "ModelsData/qwen2.5-1.5b-instruct-q4_k_m.gguf";
    public string GameModelPath { get; set; } = "ModelsData/qwen2.5-coder-3b-instruct-q4_k_m.gguf";
    public int ContextSize { get; set; } = 4096;
    public int BatchSize { get; set; } = 512;

    /// <summary>
    /// P0.2 п.1: FlashAttention — меньше compute-buffer и быстрее промпт-процессинг.
    /// При ошибке загрузки LlmLoadHelper повторяет попытку с выключенной FA (явный fallback в логе).
    /// </summary>
    public bool FlashAttention { get; set; } = true;

    /// <summary>
    /// P0.2 п.2: квантование KV-кэша ("q8_0" | "f16" | "q4_0"). Применяется только при
    /// FlashAttention=true (llama.cpp требует FA для квантованного V-кэша); неизвестное
    /// значение трактуется как f16 с пояснением в логе.
    /// </summary>
    public string KvCacheQuant { get; set; } = "q8_0";
    public string[] StopSequences { get; set; } = new[] { "<|im_end|>", "<|endoftext|>" };

    /// <summary>
    /// Бюджет истории диалога в токенах (PLAN.md п.2). 0 = авто:
    /// фактический контекст − резерв под ответ − запас на шаблон чата.
    /// </summary>
    public int HistoryTokenBudget { get; set; } = 0;

    /// <summary>Максимум токенов в ответе чат-мозга (PLAN.md п.9).</summary>
    public int MaxResponseTokens { get; set; } = 256;

    /// <summary>Температура чат-мозга по умолчанию: 0.3–0.6 для фактических ответов (PLAN.md п.7).</summary>
    public double ChatTemperature { get; set; } = 0.5;

    /// <summary>
    /// Режим рассуждений (thinking). По умолчанию выключен (/no_think + вырезание
    /// &lt;think&gt;-блоков) ради скорости ответа — как в AITradingSystem.
    /// </summary>
    public bool EnableThinking { get; set; } = false;
}

public class VoiceSettings
{
    public string VoskModelPath { get; set; } = "ModelsData/vosk-model-small-ru";
    public string WhisperModelPath { get; set; } = "ModelsData/whisper-tiny.bin";
    public string SherpaTtsModelPath { get; set; } = "ModelsData/sherpa-onnx-tts";

    /// <summary>Скорость речи Piper TTS (1.0 = нормальная).</summary>
    public double TtsSpeed { get; set; } = 1.0;
    /// <summary>
    /// P1.4 п.3: простой AEC — микрофон мьютится во время TTS (иначе Юя слышит саму себя).
    /// Без этого RMS/VAD постоянно срабатывают на собственный голос ассистента.
    /// </summary>
    public bool PauseMicDuringTts { get; set; } = true;

    public double VadRmsThreshold { get; set; } = 0.02;
    public int VadZeroCrossingThreshold { get; set; } = 150;

    /// <summary>P1.4 п.1: авто-докачка espeak-ng-data при первом старте (иначе fallback на System.Speech).</summary>
    public bool PiperDataAutoDownload { get; set; } = true;
    /// <summary>P1.4 п.1: URL архива piper с espeak-ng-data (пусто = официальный релиз).</summary>
    public string PiperDataUrl { get; set; } = "";

    /// <summary>P1.4 п.3: сколько подряд срабатываний wake-word нужно для активации (гистерезис).</summary>
    public int WakeWordActivateHits { get; set; } = 2;
    /// <summary>P1.4 п.3: сколько мс держать активацию после последнего срабатывания wake-word.</summary>
    public int WakeWordReleaseMs { get; set; } = 1500;
}

public class GameSettings
{
    public int HttpPort { get; set; } = 8080;
    public int StateUpdateIntervalMs { get; set; } = 5000;

    /// <summary>Текущая цель для GameBrain (передаётся в каждом решении).</summary>
    public string Goal { get; set; } = "Выживай, исследуй мир и добывай полезные ресурсы.";

    /// <summary>
    /// P1.1: токен X-Yui-Token для мода. Пусто = генерируется при старте и показывается
    /// в логе/UI — иначе любой локальный процесс может рулить персонажем.
    /// </summary>
    public string AuthToken { get; set; } = string.Empty;

    /// <summary>P0.3: зрение старше этого TTL помечается в промпте как устаревшее.</summary>
    public int VisionTtlMs { get; set; } = 4000;

    /// <summary>
    /// P1.4 п.5: уровень Debug для игрового цикла (/state, /vision, /actions, /result)
    /// включается флагом. По умолчанию Info — иначе лог забивается 2 раза в секунду.
    /// </summary>
    public bool VerboseLog { get; set; } = false;

    /// <summary>P0.3 п.3: решение старше этого TTL не отправляется в мод (устарело).</summary>
    public int DecisionTtlMs { get; set; } = 10000;

    /// <summary>P1.4 п.4: лимит размера тела запроса MOD-API, байт (больше — 413).</summary>
    public int MaxRequestBytes { get; set; } = 1_048_576;
    /// <summary>P1.4 п.4: таймаут чтения тела запроса, мс (медленный клиент — 408).</summary>
    public int RequestReadTimeoutMs { get; set; } = 5000;
}

/// <summary>Долговременная память: семантический поиск и LLM-экстракция фактов (PLAN.md п.10, п.3).</summary>
public class MemorySettings
{
    /// <summary>Семантический поиск по фактам (при отсутствии модели — fallback на ключевые слова).</summary>
    public bool EnableSemanticSearch { get; set; } = true;

    /// <summary>GGUF embedding-модели (multilingual-e5-small). Пустой файл/отсутствие = fallback.</summary>
    public string EmbeddingModelPath { get; set; } = "ModelsData/multilingual-e5-small-q4_k.gguf";

    public int EmbeddingContextSize { get; set; } = 512;
    public int EmbeddingBatchSize { get; set; } = 512;

    /// <summary>E5-префиксы: запрос и пассаж кодируются по-разному.</summary>
    public string EmbeddingQueryPrefix { get; set; } = "query: ";
    public string EmbeddingPassagePrefix { get; set; } = "passage: ";

    /// <summary>Минимальная cosine-близость для попадания факта в контекст.</summary>
    public double SemanticMinSimilarity { get; set; } = 0.75;

    /// <summary>LLM-экстракция фактов после ответа (фоновая, не блокирует TTS). На слабом CPU можно выключить.</summary>
    public bool EnableLlmFactExtraction { get; set; } = true;
    public int LlmFactExtractionMaxTokens { get; set; } = 200;
    public int MaxFactsPerExtraction { get; set; } = 3;
}

public class HardwareSettings
{
    /// <summary>Бэкенд llama.cpp: Auto | Cpu | Cuda12 | Vulkan. Auto: CUDA (NVIDIA) → Vulkan (AMD/Intel) → CPU.</summary>
    public string Backend { get; set; } = "Auto";

    /// <summary>Принудительный CPU-режим (эквивалент Backend=Cpu).</summary>
    public bool ForceCpu { get; set; } = false;

    /// <summary>Автоподбор слоёв/контекста под бюджет свободной VRAM/RAM (как AutoFitGpu в AITradingSystem).</summary>
    public bool AutoFitGpu { get; set; } = true;

    /// <summary>Ручное число GPU-слоёв (используется при AutoFitGpu=false; -1 = все слои).</summary>
    public int GpuLayerCount { get; set; } = -1;

    /// <summary>Минимум слоёв для оправданного оффлоада; меньше — честный CPU-режим.</summary>
    public int MinGpuLayers { get; set; } = 6;

    /// <summary>Лимит одной аллокации VRAM (MiB) для legacy AMD Polaris/Vega (PLAN.md п.6).</summary>
    public int LegacyAmdMaxAllocMb { get; set; } = 1024;

    /// <summary>Резерв VRAM (MiB) сверх доли — под систему/драйвер/игру.</summary>
    public int VramReserveMb { get; set; } = 512;

    /// <summary>Резерв RAM (MiB) сверх доли — под систему/игру.</summary>
    public int RamReserveMb { get; set; } = 2048;

    /// <summary>Доля свободной памяти при простаивающей системе (70/30).</summary>
    public double MemoryShareIdle { get; set; } = 0.7;

    /// <summary>Доля свободной памяти, когда она уже занята играми/системой (50/50).</summary>
    public double MemoryShareBusy { get; set; } = 0.5;

    /// <summary>Порог «система простаивает»: свободно ≥ этой доли от полной памяти.</summary>
    public double IdleThreshold { get; set; } = 0.7;

    /// <summary>Потоки CPU-инференса (0 = авто по физическим ядрам, P0.2 п.3).</summary>
    public int Threads { get; set; } = 0;

    /// <summary>
    /// P0.3: авторезидентность мозгов — Auto | Dual | Swap.
    /// Auto: ResidentPolicy оценивает совокупный футпринт обеих моделей по свободной памяти.
    /// </summary>
    public string Residency { get; set; } = "Auto";

    /// <summary>P1.4 п.5: после первой загрузки фильтровать нативный лог llama.cpp до WARNING (убрать KV-дамп спам).</summary>
    public bool SuppressNativeLogAfterLoad { get; set; } = true;
}