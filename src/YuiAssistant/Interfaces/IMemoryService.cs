using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
namespace YuiAssistant.Interfaces;

public interface IMemoryService
{
    Task SaveShortTermAsync(string key, string value, CancellationToken cancellationToken);
    Task<string?> GetShortTermAsync(string key, CancellationToken cancellationToken);

    /// <summary>
    /// Сохранение факта о мире Minecraft в локальный JSON (долгосрочная память).
    /// </summary>
    Task AppendLongTermFactAsync(string fact, CancellationToken cancellationToken);

    /// <summary>
    /// Поиск релевантных фактов по ключевым словам.
    /// </summary>
    Task<List<string>> RetrieveFactsAsync(string query, int topK = 3, CancellationToken cancellationToken = default);
}