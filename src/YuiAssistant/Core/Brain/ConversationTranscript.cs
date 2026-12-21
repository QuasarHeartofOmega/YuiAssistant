using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace YuiAssistant.Core.Brain;

public sealed record TranscriptEntry(string Role, string Text, DateTime AtUtc);

/// <summary>
/// P0.4 п.4: транскрипт диалога ВНЕ модели. Раньше история жила только в ChatSession,
/// и ReleaseCore() стирал разговор при любой выгрузке/свопе/перезапуске.
/// Кольцевой буфер переживает soft/hard-перезапуск и своп; сохраняется в session_transcript.json.
/// Реплей в новую сессию идёт в пределах токенного бюджета (LimitHistory остаётся источником правил).
/// </summary>
public sealed class ConversationTranscript
{
    private readonly object _gate = new();
    private readonly LinkedList<TranscriptEntry> _entries = new();
    private readonly string? _path;

    public int Capacity { get; }

    public ConversationTranscript(int capacity = 40, string? path = null)
    {
        Capacity = Math.Max(4, capacity);
        _path = path;
    }

    public int Count { get { lock (_gate) return _entries.Count; } }

    public void Append(string role, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        lock (_gate)
        {
            _entries.AddLast(new TranscriptEntry(role, text.Trim(), DateTime.UtcNow));
            while (_entries.Count > Capacity) _entries.RemoveFirst();
        }
        Save();
    }

    public IReadOnlyList<TranscriptEntry> Snapshot()
    {
        lock (_gate) return _entries.ToArray();
    }

    /// <summary>
    /// Отбор реплик для реплея: от новых к старым, пока хватает бюджета; порядок возвращается
    /// хронологический. Последняя пара (user+assistant) не выбрасывается никогда.
    /// </summary>
    public IReadOnlyList<TranscriptEntry> SelectForReplay(Func<string, int> tokenCost, int budgetTokens)
    {
        TranscriptEntry[] all;
        lock (_gate) all = _entries.ToArray();
        if (all.Length == 0) return Array.Empty<TranscriptEntry>();

        var keep = new List<TranscriptEntry>();
        var used = 0;
        for (var i = all.Length - 1; i >= 0; i--)
        {
            var cost = Math.Max(1, tokenCost(all[i].Text)) + 4;
            var isLastPair = i >= all.Length - 2;
            if (used + cost > budgetTokens && !isLastPair && keep.Count > 0) break;
            keep.Add(all[i]);
            used += cost;
        }
        keep.Reverse();
        return keep;
    }

    public void Clear()
    {
        lock (_gate) _entries.Clear();
        Save();
    }

    /// <summary>Сохранение best-effort: сбой записи не должен ронять ассистента.</summary>
    public void Save()
    {
        if (string.IsNullOrWhiteSpace(_path)) return;
        try
        {
            TranscriptEntry[] snapshot;
            lock (_gate) snapshot = _entries.ToArray();
            var json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = false });
            File.WriteAllText(_path, json);
        }
        catch (Exception) { /* диск недоступен — транскрипт остаётся в памяти */ }
    }

    public void Load()
    {
        if (string.IsNullOrWhiteSpace(_path) || !File.Exists(_path)) return;
        try
        {
            var loaded = JsonSerializer.Deserialize<List<TranscriptEntry>>(File.ReadAllText(_path));
            if (loaded == null) return;
            lock (_gate)
            {
                _entries.Clear();
                foreach (var e in loaded.TakeLast(Capacity)) _entries.AddLast(e);
            }
        }
        catch (Exception) { /* битый файл начинаем с чистого листа */ }
    }
}
