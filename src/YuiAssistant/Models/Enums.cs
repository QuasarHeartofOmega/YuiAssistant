namespace YuiAssistant.Models;

public enum AssistantState
{
    Idle,
    Listening,
    Thinking,
    Talking,
    Gaming,
    Error
}

public enum QueuePriority
{
    Low = 0,
    Normal = 1,
    Preemptive = 2
}

public enum BrainType
{
    Chat,   // Qwen2.5-1.5B-Instruct
    Game    // Qwen2.5-Coder-3B-Instruct
}

public enum ActionType
{
    Move,
    Mine,
    Place,
    Craft,
    Attack,
    UseItem,
    Wait
}

/// <summary>
/// Нативный бэкенд llama.cpp. Auto = CUDA12 (NVIDIA) → Vulkan (AMD/Intel) → CPU.
/// </summary>
public enum AiBackend
{
    Auto,
    Cpu,
    Cuda12,
    Vulkan
}

/// <summary>
/// P0.3: авторезидентность двух мозгов. Auto — решает ResidentPolicy по бюджету памяти;
/// Dual — обе модели в памяти и работают параллельно; Swap — одна модель, полосы сериализуются.
/// </summary>
public enum ResidencyMode
{
    Auto,
    Dual,
    Swap
}
