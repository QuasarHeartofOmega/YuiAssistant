using System;
using System.Threading;
using System.Threading.Tasks;

namespace YuiAssistant.Interfaces;

/// <summary>
/// Локальные эмбеддинги для семантической памяти (PLAN.md п.10).
/// Если модель не скачана или недоступна — возвращает null, вызывающий код
/// обязан использовать честный fallback (поиск по ключевым словам).
/// </summary>
public interface IEmbeddingService : IDisposable
{
    /// <summary>Идентификатор модели/конфигурации для инвалидации сохранённых векторов.</summary>
    string ModelId { get; }

    /// <summary>
    /// Вектор текста. isQuery=true добавляет префикс запроса (E5: "query: "),
    /// иначе префикс пассажа ("passage: "). null = эмбеддинги недоступны.
    /// </summary>
    Task<float[]?> EmbedAsync(string text, bool isQuery, CancellationToken cancellationToken);
}
