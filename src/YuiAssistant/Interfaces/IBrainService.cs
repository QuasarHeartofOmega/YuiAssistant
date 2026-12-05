using System.Threading;
using System.Threading.Tasks;

namespace YuiAssistant.Interfaces;

public interface IBrainService
{
    Task InitializeAsync(CancellationToken cancellationToken);
    Task<string> GenerateResponseAsync(string systemPrompt, string userPrompt, double temperature, CancellationToken cancellationToken);
    Task UnloadAsync(CancellationToken cancellationToken);
    double CurrentTokensPerSecond { get; }
    void Dispose();
}