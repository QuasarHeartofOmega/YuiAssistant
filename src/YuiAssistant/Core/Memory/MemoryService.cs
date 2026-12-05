using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using YuiAssistant.Interfaces;
using YuiAssistant.Models;

namespace YuiAssistant.Core.Memory;

/// <summary>
/// Долговременная память: JSON-хранилище фактов + векторный индекс в том же файле
/// (PLAN.md п.10). Семантический поиск через IEmbeddingService с cosine similarity;
/// при отсутствии модели — честный fallback по ключевым словам. LLM-экстракция
/// фактов (расширение п.3) идёт через изолированный инференс chat-мозга и не
/// засоряет историю диалога.
/// </summary>
public class MemoryService : IMemoryService
{
    private readonly Dictionary<string, string> _shortTerm = new();
    private readonly string _longTermPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "long_term_memory.json");
    private readonly SemaphoreSlim _fileLock = new(1, 1);
    private readonly ILogger<MemoryService> _logger;
    private readonly IEmbeddingService _embeddings;
    private readonly IBrainService _chatBrain;
    private readonly AppSettings _settings;

    public MemoryService(
        ILogger<MemoryService> logger,
        IEmbeddingService embeddings,
        IBrainService chatBrain,
        IOptions<AppSettings> settings)
    {
        _logger = logger;
        _embeddings = embeddings;
        _chatBrain = chatBrain;
        _settings = settings.Value;

        if (!File.Exists(_longTermPath))
            File.WriteAllText(_longTermPath, "[]");
    }

    public Task SaveShortTermAsync(string key, string value, CancellationToken cancellationToken)
    {
        _shortTerm[key] = value;
        return Task.CompletedTask;
    }

    public Task<string?> GetShortTermAsync(string key, CancellationToken cancellationToken)
    {
        _shortTerm.TryGetValue(key, out var value);
        return Task.FromResult(value);
    }

    public async Task AppendLongTermFactAsync(string fact, CancellationToken cancellationToken)
    {
        fact = fact.Trim();
        if (fact.Length == 0) return;

        await _fileLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var facts = await LoadFactsAsync(cancellationToken).ConfigureAwait(false);
            if (facts.Any(f => string.Equals(f.Text, fact, StringComparison.OrdinalIgnoreCase)))
                return;

            var record = new FactRecord { Text = fact, Timestamp = DateTime.UtcNow };
            await TryAttachEmbeddingAsync(record, cancellationToken).ConfigureAwait(false);
            facts.Add(record);
            await SaveFactsAsync(facts, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<List<string>> RetrieveFactsAsync(string query, int topK = 3, CancellationToken cancellationToken = default)
    {
        await _fileLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var facts = await LoadFactsAsync(cancellationToken).ConfigureAwait(false);
            if (facts.Count == 0) return new List<string>();

            var semantic = await TrySemanticSearchAsync(facts, query, topK, cancellationToken).ConfigureAwait(false);
            if (semantic is { Count: > 0 })
                return semantic;

            return KeywordSearch(facts, query, topK);
        }
        finally
        {
            _fileLock.Release();
        }
    }

    /// <summary>
    /// PLAN.md п.3 (LLM-экстракция): выделяет устойчивые факты о пользователе из хода
    /// диалога и сохраняет их. Возвращает число сохранённых фактов. Ошибки не ломают
    /// основной ответ ассистента.
    /// </summary>
    public async Task<int> ExtractAndStoreFactsAsync(string userMessage, string assistantResponse, CancellationToken cancellationToken)
    {
        if (!_settings.Memory.EnableLlmFactExtraction || string.IsNullOrWhiteSpace(userMessage))
            return 0;

        const string systemPrompt =
            "Ты — экстрактор долговременной памяти. Извлеки из реплики пользователя устойчивые факты " +
            "о нём: имя, город, предпочтения, профессии, проекты, привычки, важные даты. " +
            "Не выдумывай и не делай выводов из вопросов или команд. " +
            "Верни ТОЛЬКО JSON-массив коротких строк на русском. Если фактов нет — верни [].";

        var payload = $"Пользователь: {userMessage}\nАссистент: {assistantResponse}";

        try
        {
            var raw = await _chatBrain.GenerateIsolatedAsync(
                systemPrompt,
                payload,
                Math.Max(32, _settings.Memory.LlmFactExtractionMaxTokens),
                temperature: 0.1,
                cancellationToken).ConfigureAwait(false);

            var extracted = ParseFactArray(raw);
            int saved = 0;
            foreach (var fact in extracted.Take(Math.Max(1, _settings.Memory.MaxFactsPerExtraction)))
            {
                await AppendLongTermFactAsync(fact, cancellationToken).ConfigureAwait(false);
                saved++;
                _logger.LogInformation("Долговременная память: LLM-факт сохранён — {Fact}", fact);
            }
            return saved;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "LLM-экстракция фактов не удалась — пропускаем");
            return 0;
        }
    }

    private async Task<List<string>?> TrySemanticSearchAsync(
        List<FactRecord> facts, string query, int topK, CancellationToken ct)
    {
        if (!_settings.Memory.EnableSemanticSearch) return null;

        float[]? queryVector;
        try
        {
            queryVector = await _embeddings.EmbedAsync(query, isQuery: true, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Эмбеддинг запроса не удался — fallback на ключевые слова");
            return null;
        }
        if (queryVector == null) return null;

        bool changed = false;
        foreach (var fact in facts)
        {
            if (fact.Embedding != null &&
                fact.Embedding.Length == queryVector.Length &&
                string.Equals(fact.EmbeddingModel, _embeddings.ModelId, StringComparison.Ordinal))
                continue;

            if (await TryAttachEmbeddingAsync(fact, ct).ConfigureAwait(false))
                changed = true;
        }
        if (changed)
            await SaveFactsAsync(facts, ct).ConfigureAwait(false);

        var threshold = _settings.Memory.SemanticMinSimilarity;
        return facts
            .Where(f => f.Embedding != null && f.Embedding.Length == queryVector.Length)
            .Select(f => new { f.Text, Score = Cosine(queryVector, f.Embedding!) })
            .Where(x => x.Score >= threshold)
            .OrderByDescending(x => x.Score)
            .Take(Math.Max(1, topK))
            .Select(x => x.Text)
            .ToList();
    }

    /// <summary>true = вектор прикреплён/обновлён.</summary>
    private async Task<bool> TryAttachEmbeddingAsync(FactRecord record, CancellationToken ct)
    {
        try
        {
            var vector = await _embeddings.EmbedAsync(record.Text, isQuery: false, ct).ConfigureAwait(false);
            if (vector == null) return false;
            record.Embedding = vector;
            record.EmbeddingModel = _embeddings.ModelId;
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Не удалось построить эмбеддинг факта — сохранён без вектора");
            return false;
        }
    }

    private static List<string> KeywordSearch(List<FactRecord> facts, string query, int topK)
    {
        var keywords = query
            .Split(new[] { ' ', '\t', '\r', '\n', ',', '.', '!', '?', ':', ';', '(', ')', '"' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.Trim().ToLowerInvariant())
            .Where(w => w.Length >= 3)
            .Distinct()
            .ToArray();

        if (keywords.Length == 0) return new List<string>();

        return facts
            .Select(f => new
            {
                f.Text,
                f.Timestamp,
                Score = keywords.Count(k => f.Text.Contains(k, StringComparison.OrdinalIgnoreCase))
            })
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.Timestamp)
            .Take(Math.Max(1, topK))
            .Select(x => x.Text)
            .ToList();
    }

    private static double Cosine(float[] a, float[] b)
    {
        if (a.Length != b.Length || a.Length == 0) return 0;
        double dot = 0, na = 0, nb = 0;
        for (int i = 0; i < a.Length; i++)
        {
            dot += (double)a[i] * b[i];
            na += (double)a[i] * a[i];
            nb += (double)b[i] * b[i];
        }
        if (na <= 0 || nb <= 0) return 0;
        return dot / (Math.Sqrt(na) * Math.Sqrt(nb));
    }

    private static List<string> ParseFactArray(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new List<string>();

        var text = raw.Trim();
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewline = text.IndexOf('\n');
            if (firstNewline >= 0) text = text[(firstNewline + 1)..];
            var endFence = text.LastIndexOf("```", StringComparison.Ordinal);
            if (endFence >= 0) text = text[..endFence];
        }

        int start = text.IndexOf('[');
        int end = text.LastIndexOf(']');
        if (start < 0 || end <= start) return new List<string>();

        try
        {
            var items = JsonSerializer.Deserialize<List<string>>(text[start..(end + 1)]) ?? new List<string>();
            return items
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim().TrimEnd('.', '!'))
                .Where(s => s.Length is >= 3 and <= 240)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (JsonException)
        {
            return new List<string>();
        }
    }

    private async Task<List<FactRecord>> LoadFactsAsync(CancellationToken ct)
    {
        var json = await File.ReadAllTextAsync(_longTermPath, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<List<FactRecord>>(json) ?? new List<FactRecord>();
    }

    private async Task SaveFactsAsync(List<FactRecord> facts, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(facts, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(_longTermPath, json, ct).ConfigureAwait(false);
    }

    private class FactRecord
    {
        public string Text { get; set; } = string.Empty;
        public DateTime Timestamp { get; set; }
        public float[]? Embedding { get; set; }
        public string? EmbeddingModel { get; set; }
    }
}
