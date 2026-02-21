using System.Text.Json.Nodes;

namespace ITSwissArmyKnife.Core.Modules;

public enum CatalogMessageLevel
{
    Warning,
    Error
}

public sealed record CatalogMessage(CatalogMessageLevel Level, string Message, string? SourcePath);

public sealed record ModuleParameterDefinition(
    string? Name,
    string Type,
    string? Label,
    JsonNode? DefaultValue,
    IReadOnlyList<string> Options,
    bool Inline,
    string? PopulateScript = null,
    IReadOnlyList<string>? PopulateArgs = null);

public sealed record ModuleDefinition(
    string Id,
    string Name,
    string Category,
    int CategoryOrder,
    int Order,
    string Description,
    bool RequiresAdmin,
    string Shell,
    string RunPath,
    string ManifestPath,
    string ModuleDirectory,
    string RunScriptPath,
    bool RunScriptExists,
    IReadOnlyList<ModuleParameterDefinition> Parameters);

public sealed class ModuleCatalog
{
    public ModuleCatalog(
        IReadOnlyList<ModuleDefinition> modules,
        IReadOnlyDictionary<string, int> categoryOrder,
        IReadOnlyList<CatalogMessage> messages)
    {
        Modules = modules;
        CategoryOrder = categoryOrder;
        Messages = messages;
    }

    public IReadOnlyList<ModuleDefinition> Modules { get; }

    public IReadOnlyDictionary<string, int> CategoryOrder { get; }

    public IReadOnlyList<CatalogMessage> Messages { get; }
}
