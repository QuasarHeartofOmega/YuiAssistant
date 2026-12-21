using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using YuiAssistant.Models;

namespace YuiAssistant.Core.Hardware;

/// <summary>
/// P0.1: фактическая раскладка нативных DLL пакетов LLamaSharp.Backend.* 0.30.0.
///
/// Проверено скачиванием nupkg: в GPU-пакетах лежат ggml-base.dll, ggml.dll,
/// ggml-vulkan.dll|ggml-cuda.dll, llama.dll, mtmd.dll — БЕЗ ggml-cpu*.dll
/// (CPU-бэкенд вкомпилирован в ggml.dll) и БЕЗ cudart64_12/cublas64_12
/// (CUDA-рантайм слинкован статически в ggml-cuda.dll).
///
/// Требования поэтому задаются ПО БЭКЕНДУ. Файловый фильтр — быстрый отсев;
/// истина — пробная загрузка NativeLibrary.TryLoad (драйверы/VC++ redist проверяет ОС).
/// Версия запинена в csproj (LlamaSharpBackendVersion); при бампе сверять раскладку
/// и обновлять тесты BackendLayoutTests.
/// </summary>
public static class LlamaBackendLayout
{
    /// <summary>Версия пакетов LLamaSharp.Backend.*, под которую описана раскладка.</summary>
    public const string BackendPackageVersion = "0.30.0";

    /// <summary>Обязательные файлы бэкенда (точные имена).</summary>
    public static IReadOnlyList<string> RequiredFiles(AiBackend backend) => backend switch
    {
        AiBackend.Vulkan => new[] { "llama.dll", "ggml-base.dll", "ggml.dll", "ggml-vulkan.dll" },
        AiBackend.Cuda12 => new[] { "llama.dll", "ggml-base.dll", "ggml.dll", "ggml-cuda.dll" },
        _ => new[] { "llama.dll", "ggml-base.dll", "ggml.dll" }
    };

    /// <summary>Обязательные маски: ggml-cpu может иметь суффикс набора инструкций (avx2/haswell/noavx).</summary>
    public static IReadOnlyList<string> RequiredPatterns(AiBackend backend) =>
        backend == AiBackend.Cpu ? new[] { "ggml-cpu*.dll" } : Array.Empty<string>();

    /// <summary>Необязательные файлы: есть — предзагружаем, нет — не требуем (GPU-наборы 0.30.0).</summary>
    public static IReadOnlyList<string> OptionalFiles(AiBackend backend) =>
        backend == AiBackend.Cuda12
            ? new[] { "cudart64_12.dll", "cublasLt64_12.dll", "cublas64_12.dll" }
            : Array.Empty<string>();

    /// <summary>
    /// Быстрый фильтр раскладки. missing = первый отсутствующий обязательный файл/маска.
    /// Лишние файлы (например ggml-cpu в GPU-каталоге) не мешают.
    /// </summary>
    public static bool IsSatisfied(string? directory, AiBackend backend, out string? missing)
    {
        missing = null;
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            missing = "каталог отсутствует";
            return false;
        }

        foreach (var file in RequiredFiles(backend))
        {
            if (File.Exists(Path.Combine(directory, file))) continue;
            missing = file;
            return false;
        }

        foreach (var pattern in RequiredPatterns(backend))
        {
            if (Directory.EnumerateFiles(directory, pattern).Any()) continue;
            missing = pattern;
            return false;
        }

        return true;
    }

    /// <summary>Листинг каталога для лога: какие DLL реально лежат (или что каталога нет).</summary>
    public static string Describe(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return "(каталог не задан)";
        if (!Directory.Exists(directory)) return $"{directory}: каталога нет";
        try
        {
            var files = Directory.EnumerateFiles(directory, "*.dll")
                .Select(Path.GetFileName)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return files.Length == 0
                ? $"{directory}: DLL нет"
                : $"{directory}: {string.Join(", ", files)}";
        }
        catch (Exception ex)
        {
            return $"{directory}: листинг недоступен ({ex.GetType().Name})";
        }
    }

    /// <summary>
    /// Порядок предзагрузки зависимостей: ggml-base → ggml → (ggml-cpu только Cpu) →
    /// ggml-vulkan|ggml-cuda → llama. Отсутствующие файлы пропускаются молча.
    /// </summary>
    public static IReadOnlyList<string> PreloadOrder(AiBackend backend) => backend switch
    {
        AiBackend.Vulkan => new[] { "ggml-base", "ggml", "ggml-vulkan" },
        AiBackend.Cuda12 => new[] { "ggml-base", "ggml", "cudart64_12", "cublasLt64_12", "cublas64_12", "ggml-cuda" },
        _ => new[] { "ggml-base", "ggml", "ggml-cpu" }
    };
}
