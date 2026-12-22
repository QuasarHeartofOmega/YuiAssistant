using Xunit;
using YuiAssistant.Core.Hardware;

namespace YuiAssistant.Tests;

/// <summary>P1.4 п.5: фильтр нативного лога llama.cpp. Тесты добавлены, но НЕ запускались.</summary>
public sealed class NativeLogFilterTests
{
    [Theory]
    [InlineData(0, false, false, false)] // NONE никогда
    [InlineData(1, false, false, true)]  // INFO до загрузки
    [InlineData(4, false, false, true)]  // DEBUG до загрузки
    [InlineData(1, true, true, false)]   // INFO после загрузки — suppressed
    [InlineData(4, true, true, false)]   // DEBUG после — suppressed
    [InlineData(5, true, true, false)]   // CONT после — suppressed
    [InlineData(2, true, true, true)]    // WARN после — остаётся
    [InlineData(3, true, true, true)]    // ERROR после — остаётся
    [InlineData(1, true, false, true)]   // suppress включён, но загрузки ещё не было
    [InlineData(0, true, true, false)]   // NONE даже после
    public void ShouldLogNative_Matrix(int level, bool suppress, bool loaded, bool expected)
        => Assert.Equal(expected, GgmlNative.ShouldLogNative(level, suppress, loaded));
}
