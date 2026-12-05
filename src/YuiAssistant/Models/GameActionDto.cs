using System;
using System.Text.Json.Serialization;

namespace YuiAssistant.Models;

public class GameActionDto
{
    [JsonPropertyName("action")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public ActionType Action { get; set; }

    [JsonPropertyName("target")]
    public TargetData? Target { get; set; }

    [JsonPropertyName("duration_ms")]
    public int DurationMs { get; set; } = 500;

    [JsonPropertyName("reasoning")]
    public string Reasoning { get; set; } = string.Empty; // Для логирования и отладки
}

public class TargetData
{
    [JsonPropertyName("x")]
    public int X { get; set; }

    [JsonPropertyName("y")]
    public int Y { get; set; }

    [JsonPropertyName("z")]
    public int Z { get; set; }
}