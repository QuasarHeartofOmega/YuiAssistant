using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace YuiAssistant.Core.Game;

public sealed record Poi(string Name, string Kind, int[] Pos, string Note, DateTime AtUtc);
public sealed record DeathRecord(int[] Pos, string Cause, DateTime AtUtc);

/// <summary>
/// P1.3 п.3,7: персистентная память мира. Бот всегда знает свои координаты — «потеряться»
/// значит не помнить, где дом/ресурсы. Здесь: POI (база, сундуки, шахты, деревни, порталы),
/// места смертей, хлебные крошки, исследованные зоны. Ключ — world_id, файл рядом с exe.
/// Переживает смерть и перезапуск; в промпт уходит компактная выжимка топ-10.
/// </summary>
public sealed class WorldMemoryService
{
    private readonly object _gate = new();
    private readonly string _directory;
    private List<Poi> _pois = new();
    private List<DeathRecord> _deaths = new();
    private List<int[]> _breadcrumbs = new();
    private HashSet<string> _explored = new(StringComparer.Ordinal);

    public string WorldId { get; private set; } = string.Empty;

    public WorldMemoryService(string? directory = null) =>
        _directory = directory ?? AppContext.BaseDirectory;

    private string FilePath => Path.Combine(_directory, $"world_memory_{WorldId}.json");

    public void Bind(string worldId)
    {
        if (string.IsNullOrWhiteSpace(worldId)) return;
        lock (_gate)
        {
            WorldId = worldId.Trim();
            Load();
        }
    }

    public int[]? Home
    {
        get { lock (_gate) return _pois.FirstOrDefault(p => p.Kind is "home" or "bed")?.Pos; }
    }

    public IReadOnlyList<Poi> Pois { get { lock (_gate) return _pois.ToArray(); } }
    public IReadOnlyList<DeathRecord> Deaths { get { lock (_gate) return _deaths.ToArray(); } }
    public IReadOnlyList<int[]> Breadcrumbs { get { lock (_gate) return _breadcrumbs.ToArray(); } }

    public void AddPoi(string name, string kind, int[] pos, string note = "")
    {
        lock (_gate)
        {
            _pois.RemoveAll(p => p.Name == name && p.Kind == kind);
            _pois.Add(new Poi(name, kind, pos, note, DateTime.UtcNow));
            if (_pois.Count > 500) _pois.RemoveRange(0, _pois.Count - 500);
            Save();
        }
    }

    public void NoteDeath(int[] pos, string cause)
    {
        lock (_gate)
        {
            _deaths.Add(new DeathRecord(pos, cause, DateTime.UtcNow));
            if (_deaths.Count > 50) _deaths.RemoveAt(0);
            Save();
        }
    }

    /// <summary>Хлебные крошки в пещерах: обратный путь гарантирован даже без pathfinding.</summary>
    public void AddBreadcrumb(int[] pos)
    {
        lock (_gate)
        {
            if (_breadcrumbs.Count > 0 && Same(_breadcrumbs[^1], pos)) return;
            _breadcrumbs.Add(pos);
            if (_breadcrumbs.Count > 2000) _breadcrumbs.RemoveRange(0, _breadcrumbs.Count - 2000);
            Save();
        }
    }

    public void MarkExplored(int chunkX, int chunkZ)
    {
        lock (_gate) { _explored.Add($"{chunkX},{chunkZ}"); Save(); }
    }

    /// <summary>Незер 1:8 — координаты портала в оверворлд по точке в Незере.</summary>
    public static int[] NetherToOverworld(int[] pos) => new[] { pos[0] * 8, pos[1], pos[2] * 8 };
    public static int[] OverworldToNether(int[] pos) => new[] { pos[0] / 8, pos[1], pos[2] / 8 };

    public static double Distance(double[] a, int[] b)
    {
        var dx = a[0] - b[0]; var dy = a.Length > 1 ? a[1] - b[1] : 0; var dz = a.Length > 2 ? a[2] - b[2] : 0;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    /// <summary>Топ-N релевантных POI: по расстоянию и совпадению с целью.</summary>
    public IReadOnlyList<Poi> TopRelevant(double[] pos, string? goal, int count = 10)
    {
        lock (_gate)
        {
            var g = (goal ?? string.Empty).ToLowerInvariant();
            return _pois
                .OrderByDescending(p => g.Contains(p.Kind, StringComparison.OrdinalIgnoreCase) || g.Contains(p.Name, StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .ThenBy(p => Distance(pos, p.Pos))
                .Take(Math.Max(1, count))
                .ToArray();
        }
    }

    /// <summary>Компактная выжимка в промпт (дом, ближайшие POI, последняя смерть, крошки).</summary>
    public string Summary(double[] pos, string? goal)
    {
        lock (_gate)
        {
            if (_pois.Count == 0 && _deaths.Count == 0 && _breadcrumbs.Count == 0) return "Память мира пуста.";
            var parts = new List<string>();
            var home = _pois.FirstOrDefault(p => p.Kind is "home" or "bed");
            if (home != null) parts.Add($"дом [{string.Join(",", home.Pos)}] в {Distance(pos, home.Pos):F0}б");
            var top = TopRelevant(pos, goal, 10);
            if (top.Count > 0)
                parts.Add("POI: " + string.Join("; ", top.Select(p => $"{p.Name}({p.Kind}) [{string.Join(",", p.Pos)}] {Distance(pos, p.Pos):F0}б")));
            if (_deaths.Count > 0)
            {
                var d = _deaths[^1];
                parts.Add($"последняя смерть [{string.Join(",", d.Pos)}] ({d.Cause}) в {Distance(pos, d.Pos):F0}б");
            }
            if (_breadcrumbs.Count > 0) parts.Add($"хлебные крошки: {_breadcrumbs.Count} точек, последняя [{string.Join(",", _breadcrumbs[^1])}]");
            parts.Add($"исследовано зон: {_explored.Count}");
            return string.Join(". ", parts) + ".";
        }
    }

    /// <summary>Бюджет возвращения: дальняя цель требует еды/факелов/прочности.</summary>
    public static bool HasReturnSupplies(double distanceBlocks, int food, int torches, double toolDurability)
    {
        if (distanceBlocks <= 200) return true;
        var needFood = (int)Math.Ceiling(distanceBlocks / 400d);
        var needTorches = (int)Math.Ceiling(distanceBlocks / 64d);
        return food >= Math.Max(4, needFood) && torches >= Math.Max(8, needTorches) && toolDurability >= 0.25;
    }

    private static bool Same(int[] a, int[] b) => a.Length == b.Length && a.SequenceEqual(b);

    private sealed class Dump
    {
        public List<Poi> Pois { get; set; } = new();
        public List<DeathRecord> Deaths { get; set; } = new();
        public List<int[]> Breadcrumbs { get; set; } = new();
        public HashSet<string> Explored { get; set; } = new();
    }

    private void Save()
    {
        if (string.IsNullOrWhiteSpace(WorldId)) return;
        try
        {
            var dump = new Dump { Pois = _pois, Deaths = _deaths, Breadcrumbs = _breadcrumbs, Explored = _explored };
            File.WriteAllText(FilePath, JsonSerializer.Serialize(dump));
        }
        catch (Exception) { /* диск недоступен — память остаётся в процессе */ }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            var dump = JsonSerializer.Deserialize<Dump>(File.ReadAllText(FilePath));
            if (dump == null) return;
            _pois = dump.Pois; _deaths = dump.Deaths; _breadcrumbs = dump.Breadcrumbs;
            _explored = dump.Explored ?? new HashSet<string>();
        }
        catch (Exception) { /* битый файл — начинаем заново */ }
    }
}
