using System;
using System.Collections.Generic;
using System.Linq;

namespace YuiAssistant.Core.Game;

/// <summary>Узел прогрессии: предусловия, навыки-подцели, критерий завершения.</summary>
public sealed record ProgressionNode(string Id, string Title, string[] Requires, string[] Skills, string DoneWhen);

/// <summary>
/// P1.3 п.1: жёсткий каркас прогресса. LLM не «изобретает прогресс», а выбирает следующий
/// выполнимый шаг и параметры — это по силам 3B-модели. Предусловия проверяются по state
/// (наличие предметов/узлов), а не по желанию модели.
/// </summary>
public static class ProgressionTree
{
    public static readonly IReadOnlyList<ProgressionNode> Nodes = new[]
    {
        new ProgressionNode("wood", "Дерево и доски", Array.Empty<string>(), new[]{"mine","craft"}, "есть доски"),
        new ProgressionNode("bench", "Верстак и палки", new[]{"wood"}, new[]{"craft"}, "есть верстак"),
        new ProgressionNode("stone_tools", "Каменные инструменты", new[]{"bench"}, new[]{"mine","craft"}, "есть каменная кирка"),
        new ProgressionNode("shelter", "Укрытие и еда", new[]{"stone_tools"}, new[]{"build","eat","place"}, "есть укрытие и еда"),
        new ProgressionNode("iron", "Железо", new[]{"stone_tools"}, new[]{"mine","smelt"}, "есть железные слитки"),
        new ProgressionNode("shield_armor", "Щит и броня", new[]{"iron"}, new[]{"craft","equip"}, "есть щит"),
        new ProgressionNode("farm_bed", "Ферма и кровать", new[]{"shelter","iron"}, new[]{"build","sleep","craft"}, "есть кровать"),
        new ProgressionNode("diamonds", "Алмазы", new[]{"iron","farm_bed"}, new[]{"mine","explore"}, "есть алмазы"),
        new ProgressionNode("obsidian", "Обсидиан", new[]{"diamonds"}, new[]{"mine","use_item"}, "есть обсидиан 10+"),
        new ProgressionNode("nether", "Незер", new[]{"obsidian"}, new[]{"goto","build","explore"}, "портал построен и пройден"),
        new ProgressionNode("fortress", "Крепость Незера", new[]{"nether"}, new[]{"explore","goto","attack"}, "крепость найдена"),
        new ProgressionNode("blaze", "Ифриты и стержни", new[]{"fortress"}, new[]{"attack","shoot"}, "есть огненные стержни"),
        new ProgressionNode("ender_pearls", "Жемчуг Края", new[]{"blaze"}, new[]{"attack","give"}, "есть жемчуг 12+"),
        new ProgressionNode("stronghold", "Крепость Края", new[]{"ender_pearls"}, new[]{"explore","goto","use_item"}, "портал Края найден"),
        new ProgressionNode("dragon", "Дракон", new[]{"stronghold"}, new[]{"fight_dragon","shoot"}, "дракон побеждён")
    };

    /// <summary>Следующий выполнимый узел: все предусловия закрыты, сам ещё не завершён.</summary>
    public static ProgressionNode? Next(Func<string, bool> satisfied, IReadOnlyCollection<string>? completed = null)
    {
        var done = new HashSet<string>(completed ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        foreach (var node in Nodes)
        {
            if (done.Contains(node.Id)) continue;
            if (node.Requires.All(r => done.Contains(r) || satisfied(r))) return node;
        }
        return null;
    }

    public static ProgressionNode? ById(string id) =>
        Nodes.FirstOrDefault(n => string.Equals(n.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>Строка для промпта: текущий узел, его навыки и критерий завершения.</summary>
    public static string Describe(ProgressionNode? node) =>
        node == null
            ? "Прогрессия завершена — поддерживай базу и помогай пользователю."
            : $"Узел прогрессии: {node.Title} ({node.Id}). Навыки: {string.Join(", ", node.Skills)}. Готово, когда: {node.DoneWhen}.";
}
