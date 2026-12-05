using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace YuiAssistant.Models;

/// <summary>
/// Сверхкомпактное состояние игры. Передается каждые 5 секунд.
/// </summary>
public class SmartStateDto
{
    [JsonPropertyName("hp")]
    public float Health { get; set; }

    [JsonPropertyName("food")]
    public float Food { get; set; }

    [JsonPropertyName("pos")]
    public double[] Position { get; set; } = new double[3]; // X, Y, Z

    /// <summary>
    /// Только непустые слоты инвентаря: Key = SlotIndex, Value = ItemId
    /// </summary>
    [JsonPropertyName("inv")]
    public Dictionary<int, int> Inventory { get; set; } = new();

    [JsonPropertyName("timestamp")]
    public long Timestamp { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}