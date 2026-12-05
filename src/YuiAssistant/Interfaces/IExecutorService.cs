using System.Threading;
using System.Threading.Tasks;
namespace YuiAssistant.Interfaces;

public interface IExecutorService
{
    /// <summary>
    /// Выполнение PowerShell скрипта в песочнице с таймаутом.
    /// </summary>
    Task<(string Output, string Error, int ExitCode)> ExecutePowerShellAsync(
        string script,
        int timeoutMs = 5000,
        CancellationToken cancellationToken = default);
}