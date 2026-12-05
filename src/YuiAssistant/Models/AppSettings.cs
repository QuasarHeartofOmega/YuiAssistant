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
}

public class HardwareSettings
{
    /// <summary>
    /// Количество слоев для GPU. Для RX 590 8GB и 3B модели (Q4_K_M) 
    /// безопасно использовать 25-30 слоев. Остальное уйдет в RAM (32GB).
    /// </summary>
    public int GpuLayerCount { get; set; } = 28;
    public bool ForceCpu { get; set; } = false;
}