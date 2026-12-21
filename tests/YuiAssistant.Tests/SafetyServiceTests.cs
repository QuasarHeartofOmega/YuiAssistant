using Xunit;
using YuiAssistant.Core.Safety;

namespace YuiAssistant.Tests;

/// <summary>P1.4 п.2: белый список cmdlet'ов. Тесты НЕ запускались.</summary>
public sealed class SafetyServiceTests
{
    private readonly SafetyService _sut = new();

    [Theory]
    [InlineData("Get-ChildItem")]
    [InlineData("Get-Date")]
    [InlineData("Write-Output \"hello\"")]
    [InlineData("Get-Process | Where-Object CPU -gt 50 | Sort-Object CPU")]
    [InlineData("Get-ChildItem; Write-Output \"ok\"")]
    public void SafeCommands_AreAccepted(string script) => Assert.True(_sut.IsPowerShellScriptSafe(script));

    [Theory]
    [InlineData("Remove-Item C:\\*")]
    [InlineData("Invoke-WebRequest http://evil")]
    [InlineData("Start-Process notepad")]
    [InlineData("Set-ExecutionPolicy Unrestricted")]
    public void DangerousCommands_RequireConfirmation(string script)
    {
        Assert.True(_sut.IsPowerShellScriptSafe(script));
        Assert.True(_sut.RequiresUserConfirmation(script));
    }

    [Theory]
    [InlineData("powershell -EncodedCommand AA==")]
    [InlineData("[Convert]::FromBase64String(\"AA==\")")]
    [InlineData("iex $hidden")]
    [InlineData("cmd.exe /c del")]
    public void EvasionPatterns_AreRejected(string script) =>
        Assert.False(_sut.IsPowerShellScriptSafe(script));

    [Fact]
    public void UnknownCommand_IsRejected_WithExplanation()
    {
        Assert.False(_sut.IsPowerShellScriptSafe("Do-Something"));
        Assert.Equal("unknown:Do-Something", _sut.FirstUnsafeCommand("Do-Something"));
    }

    [Fact]
    public void ExtractCommands_HandlesPipesAndSemicolons()
    {
        var cmds = SafetyService.ExtractCommands("Get-Date | Sort-Object; Write-Output \"ok\"").ToArray();
        Assert.Contains("Get-Date", cmds);
        Assert.Contains("Sort-Object", cmds);
        Assert.Contains("Write-Output", cmds);
    }
}
