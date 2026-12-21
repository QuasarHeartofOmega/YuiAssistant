using System;
using System.IO;
using System.Linq;
using Xunit;
using YuiAssistant.Core.Hardware;
using YuiAssistant.Models;

namespace YuiAssistant.Tests;

/// <summary>
/// P0.1 п.4: раскладка LLamaSharp.Backend.* 0.30.0 зафиксирована тестом.
/// Тесты добавлены, но НЕ запускались (заказчик делает один прогон в конце проекта).
/// При бампе LlamaSharpBackendVersion сверить nupkg и обновить ожидания.
/// </summary>
public sealed class BackendLayoutTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "yui-backend-layout-" + Guid.NewGuid().ToString("N"));

    public BackendLayoutTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private string Layout(params string[] files)
    {
        var dir = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        foreach (var f in files) File.WriteAllText(Path.Combine(dir, f), "stub");
        return dir;
    }

    private static readonly string[] Vulkan030 = { "ggml-base.dll", "ggml.dll", "ggml-vulkan.dll", "llama.dll", "mtmd.dll" };
    private static readonly string[] Cuda030 = { "ggml-base.dll", "ggml.dll", "ggml-cuda.dll", "llama.dll", "mtmd.dll" };
    private static readonly string[] Cpu030 = { "ggml-base.dll", "ggml.dll", "ggml-cpu-haswell.dll", "llama.dll" };

    [Fact]
    public void Vulkan_0_30_0_Layout_IsAccepted_WithoutGgmlCpu()
    {
        var dir = Layout(Vulkan030);
        Assert.True(LlamaBackendLayout.IsSatisfied(dir, AiBackend.Vulkan, out var missing));
        Assert.Null(missing);
    }

    [Fact]
    public void Cuda_0_30_0_Layout_IsAccepted_WithoutCudartAndCublas()
    {
        var dir = Layout(Cuda030);
        Assert.True(LlamaBackendLayout.IsSatisfied(dir, AiBackend.Cuda12, out var missing));
        Assert.Null(missing);
    }

    [Fact]
    public void Cpu_0_30_0_Layout_IsAccepted_WithInstructionSetSuffix()
    {
        var dir = Layout(Cpu030);
        Assert.True(LlamaBackendLayout.IsSatisfied(dir, AiBackend.Cpu, out var missing));
        Assert.Null(missing);
    }

    [Fact]
    public void ExtraGgmlCpu_InGpuDirectory_IsNotRequired_AndDoesNotBreak()
    {
        var dir = Layout(Vulkan030.Concat(new[] { "ggml-cpu-haswell.dll" }).ToArray());
        Assert.True(LlamaBackendLayout.IsSatisfied(dir, AiBackend.Vulkan, out _));
        Assert.DoesNotContain("ggml-cpu", LlamaBackendLayout.RequiredFiles(AiBackend.Vulkan));
    }

    [Fact]
    public void Vulkan_WithoutGgmlVulkan_IsRejected_WithExactMissingFile()
    {
        var dir = Layout("ggml-base.dll", "ggml.dll", "llama.dll");
        Assert.False(LlamaBackendLayout.IsSatisfied(dir, AiBackend.Vulkan, out var missing));
        Assert.Equal("ggml-vulkan.dll", missing);
    }

    [Fact]
    public void Cuda_WithoutGgmlCuda_IsRejected()
    {
        var dir = Layout("ggml-base.dll", "ggml.dll", "llama.dll", "cudart64_12.dll");
        Assert.False(LlamaBackendLayout.IsSatisfied(dir, AiBackend.Cuda12, out var missing));
        Assert.Equal("ggml-cuda.dll", missing);
    }

    [Fact]
    public void Cpu_WithoutGgmlCpu_IsRejected()
    {
        var dir = Layout("ggml-base.dll", "ggml.dll", "llama.dll");
        Assert.False(LlamaBackendLayout.IsSatisfied(dir, AiBackend.Cpu, out var missing));
        Assert.Equal("ggml-cpu*.dll", missing);
    }

    [Fact]
    public void MissingDirectory_IsRejected_WithReason()
    {
        var dir = Path.Combine(_root, "no-such-dir");
        Assert.False(LlamaBackendLayout.IsSatisfied(dir, AiBackend.Vulkan, out var missing));
        Assert.Equal("каталог отсутствует", missing);
        Assert.Contains("каталога нет", LlamaBackendLayout.Describe(dir));
    }

    [Fact]
    public void PreloadOrder_IsBackendSpecific()
    {
        Assert.DoesNotContain("ggml-cpu", LlamaBackendLayout.PreloadOrder(AiBackend.Vulkan));
        Assert.DoesNotContain("ggml-cpu", LlamaBackendLayout.PreloadOrder(AiBackend.Cuda12));
        Assert.Contains("ggml-cpu", LlamaBackendLayout.PreloadOrder(AiBackend.Cpu));
        Assert.Equal("ggml-base", LlamaBackendLayout.PreloadOrder(AiBackend.Vulkan)[0]);
        Assert.Contains("ggml-cuda", LlamaBackendLayout.PreloadOrder(AiBackend.Cuda12));
    }

    [Fact]
    public void Describe_ListsActualDlls()
    {
        var dir = Layout(Vulkan030);
        var text = LlamaBackendLayout.Describe(dir);
        Assert.Contains("ggml-vulkan.dll", text);
        Assert.Contains("llama.dll", text);
    }

    [Fact]
    public void OptionalCudaRuntime_IsNotRequired()
    {
        Assert.DoesNotContain("cudart64_12.dll", LlamaBackendLayout.RequiredFiles(AiBackend.Cuda12));
        Assert.Contains("cudart64_12.dll", LlamaBackendLayout.OptionalFiles(AiBackend.Cuda12));
    }
}
