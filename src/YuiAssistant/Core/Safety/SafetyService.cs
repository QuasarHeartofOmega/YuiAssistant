using System;
using System.Text.RegularExpressions;
using YuiAssistant.Interfaces;

namespace YuiAssistant.Core.Safety;

public class SafetyService : ISafetyService
{
    private static readonly string[] Blacklist = new[]
    {
        "Remove-Item", "del ", "rm ", "Format-Volume", "diskpart",
        "Invoke-WebRequest", "Invoke-RestMethod", "wget", "curl",
        "Set-ExecutionPolicy", "Start-Process", "cmd.exe /c",
        "FromBase64String", "DownloadFile", "DownloadString",
        "Invoke-Expression", "iex ", "Invoke-Command"
    };

    // Используем verbatim string (@) и экранируем только необходимые символы внутри []
    private static readonly Regex SafeCharsRegex = new Regex(
        @"^[a-zA-Z0-9\s\-_.,:;()\[\]{}""'\+=\*/<>\|&!]+$",
        RegexOptions.Compiled);

    public bool IsPowerShellScriptSafe(string script)
    {
        if (string.IsNullOrWhiteSpace(script)) return false;

        foreach (var banned in Blacklist)
        {
            if (script.Contains(banned, System.StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return SafeCharsRegex.IsMatch(script);
    }
}