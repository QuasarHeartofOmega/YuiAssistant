using YuiAssistant.Core.Hardware;
using YuiAssistant.Models;

namespace YuiAssistant.Interfaces;

public interface IHardwareDetectionService
{
    /// <summary>Фактически активированный нативный бэкенд (после InitializeBackend).</summary>
    AiBackend ActiveBackend { get; }

    /// <summary>Результат разведки GPU/RAM (кэшируется, уточняется из llama после загрузки DLL).</summary>
    GpuDetectionResult Gpu { get; }

    /// <summary>
    /// Выбирает и активирует бэкенд llama.cpp (CUDA12 / Vulkan / CPU) ДО первого обращения
    /// к API LLamaSharp. Вызывается один раз при старте приложения.
    /// </summary>
    void InitializeBackend();

    /// <summary>
    /// Планировщик нагрузки: сколько слоёв и какой контекст влезает в бюджет памяти.
    /// Бюджет = доля свободной VRAM/RAM (70/30 при простаивающей системе, 50/50 когда
    /// память уже занята играми/системой) минус резерв. Возвращает план для LoadFromFile.
    /// </summary>
    ModelLoadPlan PlanModelLoad(string modelPath, int requestedContextSize, int batchSize);
}
