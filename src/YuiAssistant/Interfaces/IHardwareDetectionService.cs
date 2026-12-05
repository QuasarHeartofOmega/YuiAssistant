namespace YuiAssistant.Interfaces;

public interface IHardwareDetectionService
{
    /// <summary>
    /// Определяет доступность OpenCL и рассчитывает безопасный GpuLayerCount 
    /// для предотвращения OOM на 8GB VRAM.
    /// </summary>
    (bool isOpenClAvailable, int recommendedGpuLayers) DetectOptimalBackend();

    /// <summary>
    /// Возвращает текущее использование VRAM (приблизительно, через счетчики LLamaSharp).
    /// </summary>
    long GetEstimatedVramUsageBytes();
}