using System;
using System.Globalization;
using System.Linq;
using System.Text;
using YuiAssistant.Models;

namespace YuiAssistant.Core.Game;

/// <summary>
/// P1.1: сцена словами вместо 125 безымянных вокселей. Мод отдаёт семантику,
/// ассистент собирает компактное описание (~200 токенов), которое 3B-модель понимает.
/// Чистая функция — тестируется без сети и модели.
/// </summary>
public static class SceneNarrator
{
    public static string Describe(SmartStateV2Dto? state, GameVisionV2Dto? vision, SkillCatalog? catalog = null)
    {
        if (state == null) return "Состояние мира ещё не получено.";
        var sb = new StringBuilder();
        var p = state.Position;
        sb.Append(CultureInfo.InvariantCulture, $"Позиция [{p[0]:F0},{p[1]:F0},{p[2]:F0}], {Ru(state.TimeOfDay)}, свет {state.LightLevel}. ");
        sb.Append(CultureInfo.InvariantCulture, $"HP {state.Health:F0}/{state.MaxHealth:F0}, еда {state.Food:F0}/20");
        if (!string.IsNullOrWhiteSpace(state.Equipped.Main))
        {
            sb.Append(", в руке ").Append(state.Equipped.Main);
            var tool = state.Inventory.FirstOrDefault(i => i.Name == state.Equipped.Main && i.Durability.HasValue);
            if (tool != null) sb.Append(CultureInfo.InvariantCulture, $" (прочн. {tool.Durability!.Value * 100:F0}%)");
        }
        sb.Append(". ");

        if (vision?.Raycast is { } r)
            sb.Append(CultureInfo.InvariantCulture, $"В прицеле: {r.Name} [{string.Join(",", r.Pos)}], {r.Distance:F1} блока. ");

        if (vision is { ValuableBlocks.Count: > 0 })
            sb.Append("Рядом: ").Append(string.Join(", ", vision.ValuableBlocks.Take(5)
                .Select(b => $"{b.Name} [{string.Join(",", b.Pos)}] {b.Distance:F1}б"))).Append(". ");

        if (vision is { Dangers.Count: > 0 })
            sb.Append("Опасности: ").Append(string.Join(", ", vision.Dangers.Take(4))).Append(". ");

        if (vision is { Entities.Count: > 0 })
            sb.Append("Сущности: ").Append(string.Join(", ", vision.Entities.Take(4)
                .Select(e => $"{e.Type}{(e.IsHostile ? " (враждебна)" : "")} {e.Distance:F1}б"))).Append(". ");

        if (state.Inventory.Count > 0)
            sb.Append("Инвентарь: ").Append(string.Join(", ", state.Inventory.Take(8)
                .Select(i => $"{(string.IsNullOrWhiteSpace(i.Name) ? catalog?.ItemName(i.Id) ?? i.Id.ToString() : i.Name)} {i.Count}"))).Append(". ");

        if (state.InLava) sb.Append("В ЛАВЕ. ");
        else if (state.InWater) sb.Append("В воде. ");
        if (!string.IsNullOrWhiteSpace(state.Dimension) && state.Dimension != "overworld")
            sb.Append("Измерение: ").Append(state.Dimension).Append(". ");

        return sb.ToString().Trim();
    }

    private static string Ru(string timeOfDay) => timeOfDay switch
    {
        "night" => "ночь",
        "dusk" => "сумерки",
        "dawn" => "рассвет",
        _ => "день"
    };
}
