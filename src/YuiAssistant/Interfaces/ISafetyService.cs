namespace YuiAssistant.Interfaces;

public interface ISafetyService
{
    /// <summary>
    /// Валидация PowerShell скрипта через Regex и черный список.
    /// Возвращает true, если скрипт безопасен.
    /// </summary>
    bool IsPowerShellScriptSafe(string script);
}