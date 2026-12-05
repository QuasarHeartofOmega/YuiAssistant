using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using YuiAssistant.Interfaces;

namespace YuiAssistant.Core.Memory;

public class MemoryService : IMemoryService
{
    private readonly Dictionary<string, string> _shortTerm = new();
    private readonly string _longTermPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "long_term_memory.json");
    private readonly SemaphoreSlim _fileLock = new(1, 1);
    private readonly ILogger<MemoryService> _logger;

    public MemoryService(ILogger<MemoryService> logger)
    {
        _logger = logger;
        if (!File.Exists(_longTermPath))
        {
            File.WriteAllText(_longTermPath, "[]");
        }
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
        await _fileLock.WaitAsync(cancellationToken);
        try
        {
            var facts = await LoadFactsAsync(cancellationToken);
            // Исправлено: используем именованный тип FactRecord вместо анонимного
            facts.Add(new FactRecord { Text = fact, Timestamp = DateTime.UtcNow });
            await SaveFactsAsync(facts, cancellationToken);
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<List<string>> RetrieveFactsAsync(string query, int topK = 3, CancellationToken cancellationToken = default)
    {
        await _fileLock.WaitAsync(cancellationToken);
        try
        {
            var facts = await LoadFactsAsync(cancellationToken);
            // Простой поиск по подстроке (в продакшене здесь был бы векторный поиск)
            var matched = facts
                .Where(f => f.Text.Contains(query, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.Timestamp)
                .Take(topK)
                .Select(f => f.Text)
                .ToList();

            return matched;
        }
        finally
        {
            _fileLock.Release();
        }
    }

    private async Task<List<FactRecord>> LoadFactsAsync(CancellationToken ct)
    {
        var json = await File.ReadAllTextAsync(_longTermPath, ct);
        return JsonSerializer.Deserialize<List<FactRecord>>(json) ?? new List<FactRecord>();
    }

    private async Task SaveFactsAsync(List<FactRecord> facts, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(facts, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(_longTermPath, json, ct);
    }

    private class FactRecord
    {
        public string Text { get; set; } = string.Empty;
        public DateTime Timestamp { get; set; }
    }
}