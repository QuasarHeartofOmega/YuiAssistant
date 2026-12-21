using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using YuiAssistant.Models;

namespace YuiAssistant.Core.Game;

/// <summary>
/// P1.1: каталог навыков и легенда реестров из /v2/hello. Ассистент строит из них
/// человекочитаемую легенду для промпта и проверяет выбор модели (навык + параметры),
/// вместо opaque-ID и «надежды на валидный JSON».
/// </summary>
public sealed class SkillCatalog
{
    /// <summary>Базовый каталог v1 — мод может объявить подмножество/расширение.</summary>
    public static readonly IReadOnlyList<string> DefaultSkills = new[]
    {
        "goto", "mine", "craft", "smelt", "equip", "eat", "attack", "flee", "place", "build",
        "store", "take", "sleep", "follow", "guard", "explore", "give", "shoot", "use_item", "wait"
    };

    private readonly object _gate = new();
    private Dictionary<string, ModSkillDto> _skills = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<int, string> _blocks = new();
    private Dictionary<int, string> _items = new();

    public string ModVersion { get; private set; } = string.Empty;
    public string WorldId { get; private set; } = string.Empty;
    public bool IsDeclared { get; private set; }

    public void Apply(ModHelloDto hello)
    {
        lock (_gate)
        {
            ModVersion = hello.ModVersion;
            WorldId = hello.WorldId;
            _blocks = new Dictionary<int, string>(hello.BlockRegistry);
            _items = new Dictionary<int, string>(hello.ItemRegistry);
            _skills = hello.Skills.Count > 0
                ? hello.Skills.Where(s => !string.IsNullOrWhiteSpace(s.Name))
                    .ToDictionary(s => s.Name, s => s, StringComparer.OrdinalIgnoreCase)
                : DefaultSkills.ToDictionary(s => s, s => new ModSkillDto { Name = s }, StringComparer.OrdinalIgnoreCase);
            IsDeclared = true;
        }
    }

    public IReadOnlyList<string> SkillNames { get { lock (_gate) return _skills.Keys.OrderBy(x => x).ToArray(); } }

    public string BlockName(int id) { lock (_gate) return _blocks.TryGetValue(id, out var n) ? n : $"block#{id}"; }
    public string ItemName(int id) { lock (_gate) return _items.TryGetValue(id, out var n) ? n : $"item#{id}"; }

    /// <summary>Легенда для промпта: доступные навыки и их параметры.</summary>
    public string BuildLegend()
    {
        lock (_gate)
        {
            if (_skills.Count == 0) return "Навыки: " + string.Join(", ", DefaultSkills);
            var sb = new StringBuilder("Доступные навыки (выбери ОДИН, верни JSON {\"skill\":..., \"params\":{...}}): ");
            sb.Append(string.Join("; ", _skills.Values.Select(s =>
                s.Params.Count > 0 ? $"{s.Name}({string.Join(",", s.Params)})" : s.Name)));
            return sb.ToString();
        }
    }

    /// <summary>Проверка выбора модели: навык объявлен модом, обязательные параметры на месте.</summary>
    public bool Validate(SkillActionDto action, out string reason)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(action.Skill)) { reason = "empty-skill"; return false; }
            if (_skills.Count > 0 && !_skills.TryGetValue(action.Skill, out var declared))
            {
                reason = $"unknown-skill:{action.Skill}";
                return false;
            }
            else if (_skills.Count == 0 && !DefaultSkills.Contains(action.Skill, StringComparer.OrdinalIgnoreCase))
            {
                reason = $"unknown-skill:{action.Skill}";
                return false;
            }
            else if (_skills.TryGetValue(action.Skill, out var d2) && d2.Params.Count > 0)
            {
                var missing = d2.Params.Where(p => !action.Params.ContainsKey(p)).ToArray();
                if (missing.Length > 0) { reason = "missing-params:" + string.Join(",", missing); return false; }
            }
            reason = string.Empty;
            return true;
        }
    }
}
