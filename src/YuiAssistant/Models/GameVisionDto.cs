using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace YuiAssistant.Models;

/// <summary>
/// Структурированное зрение для экономии VRAM и токенов (вместо VLM).
/// </summary>
public class GameVisionDto
{
    /// <summary>
    /// Raycast: ID блока и координаты в прицеле.
    /// </summary>
    [JsonPropertyName("raycast")]
    public RaycastData? Raycast { get; set; }

    /// <summary>
    /// Воксельная сетка 5x5x5 вокруг игрока.
    /// Плоский массив из 125 элементов (int) для оптимизации JSON.
    /// Индекс = (x+2) + (y+2)*5 + (z+2)*25, где x,y,z от -2 до 2 относительно игрока.
    /// </summary>
    [JsonPropertyName("voxel_grid")]
    public int[] VoxelGrid { get; set; } = new int[125];

    /// <summary>
    /// Список до 5 ближайших сущностей.
    /// </summary>
    [JsonPropertyName("entities")]
    public List<EntityData> Entities { get; set; } = new();

    [JsonPropertyName("timestamp")]
    public long Timestamp { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

public class RaycastData
{
    [JsonPropertyName("block_id")]
    public int BlockId { get; set; }

    [JsonPropertyName("x")]
    public int X { get; set; }

    [JsonPropertyName("y")]
    public int Y { get; set; }

    [JsonPropertyName("z")]
    public int Z { get; set; }

    [JsonPropertyName("distance")]
    public double Distance { get; set; }
}

public class EntityData
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("rel_x")]
    public double RelX { get; set; }

    [JsonPropertyName("rel_y")]
    public double RelY { get; set; }

    [JsonPropertyName("rel_z")]
    public double RelZ { get; set; }
}