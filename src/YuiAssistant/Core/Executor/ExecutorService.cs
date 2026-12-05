using System;
using System.Management.Automation;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using YuiAssistant.Interfaces;

namespace YuiAssistant.Core.Executor;

public class ExecutorService : IExecutorService
{
    private readonly ISafetyService _safetyService;
    private readonly ILogger<ExecutorService> _logger;

    public ExecutorService(ISafetyService safetyService, ILogger<ExecutorService> logger)
    {
        _safetyService = safetyService;
        _logger = logger;
    }

    public async Task<(string Output, string Error, int ExitCode)> ExecutePowerShellAsync(string script, int timeoutMs = 5000, CancellationToken cancellationToken = default)
    {
        if (!_safetyService.IsPowerShellScriptSafe(script))
        {
            return ("", "Script blocked by safety service", -1);
        }

        return await Task.Run(() =>
        {
            using var ps = PowerShell.Create();
            ps.AddScript(script);

            var output = "";
            var error = "";
            int exitCode = 0;

            try
            {
                var results = ps.Invoke();
                foreach (var item in results)
                {
                    output += item.ToString() + Environment.NewLine;
                }

                foreach (var err in ps.Streams.Error)
                {
                    error += err.ToString() + Environment.NewLine;
                    exitCode = 1;
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                exitCode = -1;
                _logger.LogError(ex, "PowerShell execution failed");
            }

            return (output.Trim(), error.Trim(), exitCode);
        }, cancellationToken);
    }
}