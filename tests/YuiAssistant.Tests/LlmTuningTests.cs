using System;
using System.IO;
using System.Linq;
using LLama.Native;
using Xunit;
using YuiAssistant.Core.Brain;
using YuiAssistant.Core.Hardware;

namespace YuiAssistant.Tests;

/// <summary>
/// P0.2 (пп.2,3,9): контракты тюнинга инференса. Тесты добавлены, но НЕ запускались —
/// заказчик делает один прогон в конце проекта. Реальный инференс/GPU не требуются.
/// </summary>
public sealed class LlmTuningTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "yui-tuning-" + Guid.NewGuid().ToString("N"));

    public LlmTuningTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData(6, 16, 32, 6)]   // явный конфиг важнее всего
    [InlineData(0, 8, 16, 8)]    // физические ядра, не половина логических
    [InlineData(0, 16, 32, 8)]   // потолок 8 для 1.5–3B
    [InlineData(0, 2, 4, 2)]     // слабый ПК не получает «минимум 4»
    [InlineData(0, 0, 8, 4)]     // WMI недоступен → половина логических
    [InlineData(0, 0, 1, 1)]
    public void Threads_PreferPhysicalCores_WithCeiling(int configured, int physical, int logical, int expected) =>
        Assert.Equal(expected, LlmTuningPolicy.ResolveThreads(configured, physical, logical));

    [Fact]
    public void KvQuant_Q8_RequiresFlashAttention()
    {
        Assert.True(LlmTuningPolicy.ResolveKvCacheType(true, "q8_0", out var t, out _));
        Assert.Equal(GGMLType.GGML_TYPE_Q8_0, t);

        Assert.False(LlmTuningPolicy.ResolveKvCacheType(false, "q8_0", out var t2, out var note));
        Assert.Equal(GGMLType.GGML_TYPE_F16, t2);
        Assert.Contains("FlashAttention", note);
    }

    [Theory]
    [InlineData("f16")]
    [InlineData("none")]
    [InlineData("")]
    [InlineData("q99_9")]
    public void KvQuant_UnknownOrDisabled_FallsBackToF16(string name)
    {
        Assert.False(LlmTuningPolicy.ResolveKvCacheType(true, name, out var t, out _));
        Assert.Equal(GGMLType.GGML_TYPE_F16, t);
    }

    [Fact]
    public void JsonAntiPrompts_AddBlankLineStop_AndKeepConfigured()
    {
        var stops = LlmTuningPolicy.JsonAntiPrompts(new[] { "<|im_end|>" });
        Assert.Contains("<|im_end|>", stops);
        Assert.Contains("\n\n", stops);
        Assert.Equal(stops.Count, stops.Distinct().Count());
    }

    [Fact]
    public void Speed_SeparatesPromptEvalFromGeneration()
    {
        var start = new DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
        var first = start.AddMilliseconds(800);
        var end = first.AddSeconds(2);
        var m = InferenceSpeed.Measure(start, first, end, 41); // 1-й токен — prompt eval, 40 — генерация
        Assert.Equal(800, m.PromptEvalMs, 3);
        Assert.Equal(20, m.GenerationTokensPerSecond, 3);
        Assert.Equal(41, m.Tokens);
        Assert.True(m.TotalTokensPerSecond < m.GenerationTokensPerSecond);
        Assert.Contains("prompt_eval_ms=800", m.Summary());
    }

    [Fact]
    public void Speed_NoTokens_NoDivisionByZero()
    {
        var start = new DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
        var m = InferenceSpeed.Measure(start, null, start.AddSeconds(3), 0);
        Assert.Equal(0, m.GenerationTokensPerSecond);
        Assert.Equal(0, m.TotalTokensPerSecond);
        Assert.Equal(3000, m.PromptEvalMs, 3);
    }

    [Theory]
    [InlineData("NumberOfCores=8\r\nNumberOfCores=8\r\n", 16)]
    [InlineData("8\n", 8)]
    [InlineData("", 0)]
    [InlineData(null, 0)]
    [InlineData("мусор", 0)]
    public void PhysicalCores_ParsesWmiAndCim(string? output, int expected) =>
        Assert.Equal(expected, CpuCapabilityProbe.ParseWmiCores(output));

    [Fact]
    public void CopiedCpuBackends_ReadsInstructionSetSuffixes()
    {
        File.WriteAllText(Path.Combine(_root, "ggml-cpu-haswell.dll"), "stub");
        File.WriteAllText(Path.Combine(_root, "ggml-cpu-sandybridge.dll"), "stub");
        File.WriteAllText(Path.Combine(_root, "llama.dll"), "stub");
        var sets = CpuCapabilityProbe.CopiedCpuBackends(_root);
        Assert.Contains("haswell", sets);
        Assert.Contains("sandybridge", sets);
        Assert.DoesNotContain("llama", sets);
    }

    [Fact]
    public void SupportedInstructionSet_IsOneOfKnown()
    {
        var isa = CpuCapabilityProbe.SupportedInstructionSet();
        Assert.Contains(isa, new[] { "avx512", "avx2", "avx", "noavx" });
    }
}
