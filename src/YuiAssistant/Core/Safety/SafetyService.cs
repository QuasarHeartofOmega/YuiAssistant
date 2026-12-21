using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using YuiAssistant.Interfaces;
using YuiAssistant.Models;

namespace YuiAssistant.Core.Safety;

/// <summary>
/// P1.4 п.2: БЕЛЫЙ список cmdlet'ов вместо чёрного. Чёрный список обходится алиасами,
/// обфускацией (base64, -enc, iex) и переносом в строковые переменные принципиально —
/// любой достаточно настойчивый промпт найдёт обход. Белый список проверяет структуру:
/// цепочка команд (пайпы/операторы) должна состоять из известных команд, а аргументы
/// — из безопасных значений (путь/число/имя), либо требовать подтверждения пользователя.
/// </summary>
public class SafetyService : ISafetyService
{
    /// <summary>Белый список cmdlet'ов, которые модель может выполнять без подтверждения.</summary>
    public static readonly IReadOnlySet<string> SafeCmdlets = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Get-ChildItem","Get-Item","Get-ItemProperty","Get-Location","Get-Date","Get-TimeZone",
        "Get-Process","Get-Service","Get-ComputerInfo","Get-WmiObject","Get-CimInstance",
        "Get-Command","Get-Help","Get-Alias","Get-Variable","Get-Content","Get-Clipboard",
        "Get-Module","Get-PSProvider","Get-PSDrive","Get-Volume","Get-Disk",
        "Write-Output","Write-Host","Write-Information","Write-Verbose","Write-Debug",
        "Select-Object","Where-Object","Sort-Object","Group-Object","Measure-Object",
        "Format-List","Format-Table","Format-Wide","ConvertTo-Json","ConvertFrom-Json",
        "Join-Path","Resolve-Path","Test-Path","Split-Path",
        "Set-Location","Push-Location","Pop-Location","Clear-Host","Start-Sleep","New-Object",
        "Import-Module","Get-Module"
    };

    /// <summary>
    /// Cmdlet'ы, которые требуют явного подтверждения голосом/кнопкой: запись в ФС, сеть,
    /// реестр, остановка/перезапуск сервисов, PowerShell-исполнение строк (Invoke-Expression).
    /// </summary>
    public static readonly IReadOnlySet<string> ConfirmedCmdlets = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Remove-Item","Remove-Service","Remove-Variable","Remove-Module","Remove-ItemProperty",
        "Set-Item","Set-ItemProperty","Set-Content","Set-Location","Set-Alias","Set-ExecutionPolicy",
        "Clear-Content","Clear-Item","Clear-ItemProperty","New-Item","New-Service","New-ItemProperty",
        "Start-Process","Start-Service","Stop-Process","Stop-Service","Stop-Computer","Restart-Computer",
        "Invoke-WebRequest","Invoke-RestMethod","Invoke-Expression","Invoke-Command",
        "Format-Volume","Clear-RecycleBin","diskpart","reg","regedit",
        "wget","curl"
    };

    private static readonly Regex SafeCharsRegex = new Regex(
        @"^[a-zA-Z0-9\s\-_.,:;()\[\]{}""\'\+=\*/<>\|&!]+$",
        RegexOptions.Compiled);

    /// <summary>Скрытые обходы — их наличие в тексте всегда делает команду небезопасной.</summary>
    private static readonly string[] EvasionMarkers = new[]
    {
        "-EncodedCommand", "-Enc ", "FromBase64String", "iex ", "Invoke-Expression",
        "cmd.exe /c", "powershell -", "& ", "sc create", "schtasks"
    };

    /// <summary>
    /// Проверка по белому списку: каждая команда в цепочке известна и безопасна.
    /// Если команда требует подтверждения — помечаем (не отказываем: UI должен спросить).
    /// </summary>
    public bool IsPowerShellScriptSafe(string script)
    {
        if (string.IsNullOrWhiteSpace(script)) return false;

        foreach (var ev in EvasionMarkers)
            if (script.Contains(ev, StringComparison.OrdinalIgnoreCase)) return false;

        if (!SafeCharsRegex.IsMatch(script)) return false;

        foreach (var cmd in ExtractCommands(script))
        {
            if (SafeCmdlets.Contains(cmd)) continue;
            if (ConfirmedCmdlets.Contains(cmd)) continue;
            return false;   // неизвестная команда — отказ
        }
        return true;
    }

    /// <summary>Требует ли скрипт подтверждения пользователя (есть хотя бы одна «опасная» команда).</summary>
    public bool RequiresUserConfirmation(string script)
    {
        if (string.IsNullOrWhiteSpace(script)) return false;
        foreach (var cmd in ExtractCommands(script))
            if (ConfirmedCmdlets.Contains(cmd)) return true;
        return false;
    }

    /// <summary>Первая неизвестная или опасная команда — для логирования/объяснения отказа.</summary>
    public string? FirstUnsafeCommand(string script)
    {
        if (string.IsNullOrWhiteSpace(script)) return "empty";
        foreach (var ev in EvasionMarkers)
            if (script.Contains(ev, StringComparison.OrdinalIgnoreCase)) return "evasion:" + ev.Trim();
        foreach (var cmd in ExtractCommands(script))
            if (!SafeCmdlets.Contains(cmd) && !ConfirmedCmdlets.Contains(cmd)) return "unknown:" + cmd;
        return null;
    }

    /// <summary>
    /// Простой парсер: команды = первое слово после ; | && || и в начале строки,
    /// пропуская комментарии (#). Не полный AST, но покрывает типовые цепочки и пайпы.
    /// </summary>
    internal static IEnumerable<string> ExtractCommands(string script)
    {
        foreach (var rawLine in script.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("#")) continue;
            foreach (var part in Regex.Split(line, @"[;|&]+|\|\||&&"))
            {
                var p = part.Trim();
                if (p.Length == 0) continue;
                var first = Regex.Match(p, @"^[\$]?([A-Za-z][A-Za-z0-9_\-]*)").Groups[1].Value;
                if (string.IsNullOrWhiteSpace(first)) continue;
                yield return first;
            }
        }
    }
}
