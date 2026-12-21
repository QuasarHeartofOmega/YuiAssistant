using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace YuiAssistant.Models;

/// <summary>
/// P1.1: контракт MOD-API v2. Принцип: LLM понимает текст, а не воксели — мод делает
/// дешёвую предобработку восприятия и отдаёт сцену словами + точные числа, реестр
/// блоков/предметов и каталог навыков. Оpaque-ID и легенда внутри Goal уходят в прошлое.
/// v1-эндпоинты сохраняются на переходный период.
/// </summary>
public class ModHelloDto
{
    [JsonPropertyName("mod_version")] public string ModVersion { get; set; } = string.Empty;
    [JsonPropertyName("api_version")] public int ApiVersion { get; set; } = 2;
    /// <summary>int ↔ minecraft:... — реестр блоков.</summary>
    [JsonPropertyName("block_registry")] public Dictionary<int, string> BlockRegistry { get; set; } = new();
    [JsonPropertyName("item_registry")] public Dictionary<int, string> ItemRegistry { get; set; } = new();
    /// <summary>Каталог навыков мода с параметрами.</summary>
    [JsonPropertyName("skills")] public List<ModSkillDto> Skills { get; set; } = new();
    [JsonPropertyName("world_id")] public string WorldId { get; set; } = string.Empty;
}

public class ModSkillDto
{
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("params")] public List<string> Params { get; set; } = new();
    [JsonPropertyName("description")] public string Description { get; set; } = string.Empty;
}

public class InventorySlotDto
{
    [JsonPropertyName("slot")] public int Slot { get; set; }
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("count")] public int Count { get; set; }
    /// <summary>Прочность 0..1 (1 = новый). null = непрочный предмет.</summary>
    [JsonPropertyName("durability")] public double? Durability { get; set; }
}

public class EffectDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("duration")] public int DurationSeconds { get; set; }
}

public class EquippedDto
{
    [JsonPropertyName("main")] public string Main { get; set; } = string.Empty;
    [JsonPropertyName("off")] public string Off { get; set; } = string.Empty;
    [JsonPropertyName("armor")] public List<string> Armor { get; set; } = new();
}

/// <summary>/v2/state: расширенное состояние (hp/food/pos/inv v1 + всё ниже).</summary>
public class SmartStateV2Dto
{
    [JsonPropertyName("hp")] public float Health { get; set; }
    [JsonPropertyName("max_hp")] public float MaxHealth { get; set; } = 20f;
    [JsonPropertyName("food")] public float Food { get; set; }
    [JsonPropertyName("armor")] public float Armor { get; set; }
    [JsonPropertyName("xp_level")] public int XpLevel { get; set; }
    [JsonPropertyName("effects")] public List<EffectDto> Effects { get; set; } = new();
    [JsonPropertyName("equipped")] public EquippedDto Equipped { get; set; } = new();
    [JsonPropertyName("pos")] public double[] Position { get; set; } = new double[3];
    [JsonPropertyName("inv")] public List<InventorySlotDto> Inventory { get; set; } = new();
    [JsonPropertyName("dimension")] public string Dimension { get; set; } = "overworld";
    [JsonPropertyName("biome")] public string Biome { get; set; } = string.Empty;
    [JsonPropertyName("time_of_day")] public string TimeOfDay { get; set; } = "day";
    [JsonPropertyName("light_level")] public int LightLevel { get; set; } = 15;
    [JsonPropertyName("weather")] public string Weather { get; set; } = "clear";
    [JsonPropertyName("on_ground")] public bool OnGround { get; set; } = true;
    [JsonPropertyName("in_water")] public bool InWater { get; set; }
    [JsonPropertyName("in_lava")] public bool InLava { get; set; }
    [JsonPropertyName("velocity")] public double[] Velocity { get; set; } = new double[3];
    [JsonPropertyName("bed_spawn_pos")] public double[]? BedSpawnPos { get; set; }
    [JsonPropertyName("world_id")] public string WorldId { get; set; } = string.Empty;
    [JsonPropertyName("timestamp")] public long Timestamp { get; set; }
}

public class NamedBlockDto
{
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("pos")] public int[] Pos { get; set; } = new int[3];
    [JsonPropertyName("dist")] public double Distance { get; set; }
}

public class EntityV2Dto
{
    [JsonPropertyName("type")] public string Type { get; set; } = string.Empty;
    [JsonPropertyName("hp")] public float Hp { get; set; }
    [JsonPropertyName("is_hostile")] public bool IsHostile { get; set; }
    [JsonPropertyName("distance")] public double Distance { get; set; }
    [JsonPropertyName("equipment")] public List<string> Equipment { get; set; } = new();
    [JsonPropertyName("rel")] public double[] Rel { get; set; } = new double[3];
}

/// <summary>/v2/vision: семантическая сводка + сырые данные; воксели только по запросу.</summary>
public class GameVisionV2Dto
{
    [JsonPropertyName("raycast")] public NamedBlockDto? Raycast { get; set; }
    [JsonPropertyName("entities")] public List<EntityV2Dto> Entities { get; set; } = new();
    [JsonPropertyName("valuable_blocks")] public List<NamedBlockDto> ValuableBlocks { get; set; } = new();
    [JsonPropertyName("dangers")] public List<string> Dangers { get; set; } = new();
    [JsonPropertyName("structures")] public List<NamedBlockDto> Structures { get; set; } = new();
    /// <summary>Опционально 9×9×9 (729) по запросу — для стройки/копки.</summary>
    [JsonPropertyName("voxel_grid")] public int[]? VoxelGrid { get; set; }
    [JsonPropertyName("voxel_size")] public int VoxelSize { get; set; } = 5;
    [JsonPropertyName("timestamp")] public long Timestamp { get; set; }
}

/// <summary>/v2/event: немедленная побудка стратега, не ждать таймера.</summary>
public class GameEventDto
{
    [JsonPropertyName("type")] public string Type { get; set; } = string.Empty;
    [JsonPropertyName("data")] public Dictionary<string, JsonElement> Data { get; set; } = new();
    [JsonPropertyName("timestamp")] public long Timestamp { get; set; }
}

/// <summary>Действие-навык: LLM выбирает навык с параметрами, а не сырые координаты.</summary>
public class SkillActionDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("skill")] public string Skill { get; set; } = "wait";
    [JsonPropertyName("params")] public Dictionary<string, JsonElement> Params { get; set; } = new();
    [JsonPropertyName("priority")] public string Priority { get; set; } = "normal";
    [JsonPropertyName("ttl_ms")] public int TtlMs { get; set; } = 60000;
    [JsonPropertyName("reasoning")] public string Reasoning { get; set; } = string.Empty;
}

/// <summary>/v2/result: замыкание цикла — без обратной связи агент повторяет ошибки.</summary>
public class SkillResultDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("status")] public string Status { get; set; } = "done"; // done|failed|cancelled|progress
    [JsonPropertyName("reason")] public string Reason { get; set; } = string.Empty;
    [JsonPropertyName("progress")] public int Progress { get; set; }
    [JsonPropertyName("delta")] public Dictionary<string, JsonElement> Delta { get; set; } = new();
}

/// <summary>/v2/control: pause/resume/cancel группы действий (голос «стоп» → мод прекращает).</summary>
public class ModControlDto
{
    [JsonPropertyName("command")] public string Command { get; set; } = "pause"; // pause|resume|cancel
    [JsonPropertyName("group")] public string Group { get; set; } = "all";
}
