using SPTarkov.Server.Core.Models.Spt.Mod;

namespace TeamQuests;

public record TeamQuestsMetadata : IModMetadata
{
    public string ModGuid { get; init; } = "com.january.teamquests";

    public string Name { get; init; } = "TeamQuests";

    public string Author { get; init; } = "january";

    public SemanticVersioning.Version Version { get; init; } = SemanticVersioning.Version.Parse("5.0.1-beta.1");

    public SemanticVersioning.Range SptVersion { get; init; } = SemanticVersioning.Range.Parse("~5.0.0");

    public bool HasPrepatcher { get; init; } = false;

    public List<string>? Contributors { get; init; }

    public string? Url { get; init; } = "https://github.com/januarythefirst/TeamQuests";

    public string? License { get; init; } = "MIT";

    public Dictionary<string, SemanticVersioning.Range>? ModDependencies { get; init; }

    public List<string>? Incompatibilities { get; init; } = new List<string>();
}
