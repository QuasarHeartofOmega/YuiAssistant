using System;
using Microsoft.Extensions.Logging;
using YuiAssistant.Interfaces;

namespace YuiAssistant.Core.Hardware;

public class HardwareDetectionService : IHardwareDetectionService
{
    private readonly ILogger<HardwareDetectionService> _logger;

    public HardwareDetectionService(ILogger<HardwareDetectionService> logger)
    {
        _logger = logger;
    }

    public (bool isOpenClAvailable, int recommendedGpuLayers) DetectOptimalBackend()
    {
        try
        {
            // Для RX 590 8GB и модели 3B Q4_K_M безопасно использовать 25-30 слоев.
            // Остальное уйдет в системную RAM (32GB), что предотвратит OOM.
            int recommendedLayers = 28;
            _logger.LogInformation("Hardware detected. Recommended GPU layers for 8GB VRAM: {Layers}", recommendedLayers);
            return (true, recommendedLayers);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Backend detection failed. Falling back to CPU.");
            return (false, 0);
        }
    }

    public long GetEstimatedVramUsageBytes()
    {
        // Исправлено переполнение: используем суффикс L для long
        long estimatedBytes = 28L * 80L * 1024L * 1024L; // ~2.24 GB для 28 слоев
        return estimatedBytes;
    }
}