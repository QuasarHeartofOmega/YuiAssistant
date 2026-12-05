namespace YuiAssistant.Models;

public class AppSettings
{
    public LlmSettings Llm { get; set; } = new();
    public VoiceSettings Voice { get; set; } = new();
    public GameSettings Game { get; set; } = new();
    public HardwareSettings Hardware { get; set; } = new();
}

public class LlmSettings
{
    public string ChatModelPath { get; set; } = "ModelsData/qwen2.5-1.5b-instruct-q4_k_m.gguf";
    public string GameModelPath { get; set; } = "ModelsData/qwen2.5-coder-3b-instruct-q4_k_m.gguf";
    public int ContextSize { get; set; } = 4096;
    public int BatchSize { get; set; } = 512;
    public string[] StopSequences { get; set; } = new[] { "<|im_end|>", "<|endoftext|>" };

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
    public double VadRmsThreshold { get; set; } = 0.02;
    public int VadZeroCrossingThreshold { get; set; } = 150;
}

public class GameSettings
{
    public int HttpPort { get; set; } = 8080;
    public int StateUpdateIntervalMs { get; set; } = 5000;

    /// <summary>Текущая цель для GameBrain (передаётся в каждом решении).</summary>
    public string Goal { get; set; } = "Выживай, исследуй мир и добывай полезные ресурсы.";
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

    /// <summary>Потоки CPU-инференса (0 = половина логических ядер).</summary>
    public int Threads { get; set; } = 0;
}