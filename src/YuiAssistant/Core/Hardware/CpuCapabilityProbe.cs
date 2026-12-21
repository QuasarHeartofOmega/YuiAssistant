using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Intrinsics.X86;
using Microsoft.Extensions.Logging;

namespace YuiAssistant.Core.Hardware;

/// <summary>
/// P0.2 пп.3–4: возможности CPU — набор инструкций и число ФИЗИЧЕСКИХ ядер.
/// Зачем: (1) половина логических ядер для 1.5–3B даёт деградацию из-за синхронизации;
/// (2) сборка копирует один набор ggml-cpu (csproj LlamaCpuAvxLevel), и несовпадение
/// с возможностями машины должно быть видно в логе, а не угадываться.
/// </summary>
public static class CpuCapabilityProbe
{
    private static int _cachedPhysicalCores;

    /// <summary>Лучший набор инструкций, доступный на этой машине.</summary>
    public static string SupportedInstructionSet()
    {
        if (Avx512F.IsSupported) return "avx512";
        if (Avx2.IsSupported) return "avx2";
        if (Avx.IsSupported) return "avx";
        return "noavx";
    }

    /// <summary>Какие наборы ggml-cpu реально скопированы в вывод (по именам DLL).</summary>
    public static IReadOnlyList<string> CopiedCpuBackends(string? baseDirectory = null)
    {
        var dir = baseDirectory ?? AppContext.BaseDirectory;
        if (!Directory.Exists(dir)) return Array.Empty<string>();
        try
        {
            return Directory.EnumerateFiles(dir, "ggml-cpu*.dll")
                .Select(p => Path.GetFileNameWithoutExtension(p) ?? string.Empty)
                .Select(n => n.StartsWith("ggml-cpu-", StringComparison.OrdinalIgnoreCase) ? n[9..] : "generic")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception)
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// Физические ядра (сумма Win32_Processor.NumberOfCores). 0 = определить не удалось.
    /// Кэшируется: WMI/PowerShell запускается один раз за процесс.
    /// </summary>
    public static int PhysicalCoreCount(ILogger? logger = null)
    {
        if (_cachedPhysicalCores > 0) return _cachedPhysicalCores;

        var cores = ParseWmiCores(GpuProbe.RunTool("wmic", "cpu get NumberOfCores /value", 4000));
        if (cores <= 0)
            cores = ParseWmiCores(GpuProbe.RunTool("powershell",
                "-NoProfile -NonInteractive -Command \"(Get-CimInstance Win32_Processor).NumberOfCores\"", 6000));

        if (cores <= 0)
            logger?.LogDebug("Физические ядра определить не удалось (wmic/CIM недоступны) — используется половина логических");

        _cachedPhysicalCores = Math.Max(0, cores);
        return _cachedPhysicalCores;
    }

    /// <summary>Разбор вывода wmic (/value) и CIM (просто числа).</summary>
    public static int ParseWmiCores(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return 0;
        var sum = 0;
        foreach (var line in output.Split('\n'))
        {
            var t = line.Trim();
            if (t.Length == 0) continue;
            var idx = t.IndexOf('=');
            var value = idx >= 0 ? t[(idx + 1)..].Trim() : t;
            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0)
                sum += n;
        }
        return sum;
    }

    /// <summary>Строка self-check для лога: ISA машины vs скопированный набор, ядра, рекомендация.</summary>
    public static string Describe(ILogger? logger = null)
    {
        var supported = SupportedInstructionSet();
        var copied = CopiedCpuBackends();
        var physical = PhysicalCoreCount(logger);
        var logical = Environment.ProcessorCount;
        var recommended = Brain.LlmTuningPolicy.ResolveThreads(0, physical, logical);
        var copiedText = copied.Count == 0 ? "не найдены (CPU-набор не скопирован?)" : string.Join(", ", copied);
        var hint = copied.Count > 0 && !copied.Contains(supported, StringComparer.OrdinalIgnoreCase)
            ? $" — ВНИМАНИЕ: скопирован не лучший набор для этой машины (поддерживается {supported}; пересоберите с -p:LlamaCpuAvxLevel={supported})"
            : string.Empty;
        return $"CPU self-check: isa={supported}, ggml-cpu={copiedText}, physical_cores={physical}, logical_cores={logical}, recommended_threads={recommended}{hint}";
    }
}
