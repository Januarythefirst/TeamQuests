using System.Text.Json;
using System.Text.Json.Serialization;

namespace TeamQuests;

/// <summary>
/// 服务端模组配置（放在 user/mods/TeamQuests/config.json）：
/// teams 里每项是一支队伍，members 是玩家档案 id（= user/profiles/&lt;id&gt;.json 的文件名，也是账号 sessionId）
/// </summary>
public class TeamQuestsConfig
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("logSync")]
    public bool LogSync { get; set; } = true;

    [JsonPropertyName("teams")]
    public List<TeamDefinition> Teams { get; set; } = new();
}

public class TeamDefinition
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("members")]
    public List<string> Members { get; set; } = new();
}

public static class TeamQuestsConfigLoader
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static TeamQuestsConfig LoadOrCreate(string directory)
    {
        var path = Path.Combine(directory, "config.json");
        try
        {
            if (!File.Exists(path))
            {
                var defaultConfig = new TeamQuestsConfig();
                File.WriteAllText(path, JsonSerializer.Serialize(defaultConfig, Options));
                return defaultConfig;
            }

            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<TeamQuestsConfig>(json, Options) ?? new TeamQuestsConfig();
        }
        catch
        {
            return new TeamQuestsConfig();
        }
    }
}
