using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ITSwissArmyKnife.Core.Modules;

public sealed class ModuleCatalogLoader
{
    private const string ModuleManifestFileName = "module.json";
    private const string CategoriesFileName = "categories.json";
    private const string DefaultShell = "Pwsh";
    private const string DefaultRunPath = "run.ps1";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public ModuleCatalog Load(string modulesRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modulesRoot);

        var fullModulesRoot = Path.GetFullPath(modulesRoot);
        if (!Directory.Exists(fullModulesRoot))
        {
            throw new DirectoryNotFoundException($"Modules directory not found: {fullModulesRoot}");
        }

        var messages = new List<CatalogMessage>();
        var categoryOrder = LoadCategoryOrder(fullModulesRoot, messages);
        var modules = new List<ModuleDefinition>();

        foreach (var manifestPath in Directory.EnumerateFiles(fullModulesRoot, ModuleManifestFileName, SearchOption.AllDirectories))
        {
            if (IsUnderHelperDirectory(fullModulesRoot, manifestPath))
            {
                continue;
            }

            LoadModule(manifestPath, categoryOrder, messages, modules);
        }

        var sortedModules = modules
            .OrderBy(module => module.CategoryOrder)
            .ThenBy(module => module.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(module => module.Order)
            .ThenBy(module => module.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new ModuleCatalog(
            sortedModules,
            new ReadOnlyDictionary<string, int>(categoryOrder),
            messages.AsReadOnly());
    }

    private static void LoadModule(
        string manifestPath,
        IReadOnlyDictionary<string, int> categoryOrder,
        ICollection<CatalogMessage> messages,
        ICollection<ModuleDefinition> modules)
    {
        ModuleManifestDto? dto;
        try
        {
            var json = File.ReadAllText(manifestPath, Encoding.UTF8);
            dto = JsonSerializer.Deserialize<ModuleManifestDto>(json, SerializerOptions);
        }
        catch (Exception ex)
        {
            messages.Add(new CatalogMessage(CatalogMessageLevel.Error, $"Failed to parse module manifest: {ex.Message}", manifestPath));
            return;
        }

        if (dto is null)
        {
            messages.Add(new CatalogMessage(CatalogMessageLevel.Error, "Module manifest is empty.", manifestPath));
            return;
        }

        var name = dto.Name?.Trim();
        var category = dto.Category?.Trim();
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(category))
        {
            messages.Add(new CatalogMessage(CatalogMessageLevel.Error, "Module manifest must include Name and Category.", manifestPath));
            return;
        }

        var moduleDirectory = Path.GetDirectoryName(manifestPath);
        if (string.IsNullOrWhiteSpace(moduleDirectory))
        {
            messages.Add(new CatalogMessage(CatalogMessageLevel.Error, "Unable to resolve module directory.", manifestPath));
            return;
        }

        var runPath = string.IsNullOrWhiteSpace(dto.RunPath) ? DefaultRunPath : dto.RunPath.Trim();
        var runScriptPath = Path.GetFullPath(Path.Combine(moduleDirectory, runPath));
        var runScriptExists = File.Exists(runScriptPath);
        if (!runScriptExists)
        {
            messages.Add(new CatalogMessage(CatalogMessageLevel.Warning, "Run script does not exist for this module.", manifestPath));
        }

        var parameters = (dto.Params ?? [])
            .Select(MapParameter)
            .ToArray();

        var categorySortOrder = categoryOrder.TryGetValue(category, out var configuredOrder)
            ? configuredOrder
            : int.MaxValue;

        modules.Add(new ModuleDefinition(
            Id: BuildModuleId(dto.Id, name),
            Name: name,
            Category: category,
            CategoryOrder: categorySortOrder,
            Order: dto.Order ?? int.MaxValue,
            Description: dto.Description?.Trim() ?? string.Empty,
            RequiresAdmin: dto.RequiresAdmin ?? false,
            Shell: string.IsNullOrWhiteSpace(dto.Shell) ? DefaultShell : dto.Shell.Trim(),
            RunPath: runPath,
            ManifestPath: manifestPath,
            ModuleDirectory: moduleDirectory,
            RunScriptPath: runScriptPath,
            RunScriptExists: runScriptExists,
            Parameters: parameters));
    }

    private static ModuleParameterDefinition MapParameter(ModuleParameterDto parameter)
    {
        var normalizedType = string.IsNullOrWhiteSpace(parameter.Type) ? "text" : parameter.Type.Trim();
        var options = (parameter.Options ?? [])
            .Where(option => !string.IsNullOrWhiteSpace(option))
            .Select(option => option.Trim())
            .ToArray();
        var populateArgs = (parameter.PopulateArgs ?? [])
            .Where(arg => !string.IsNullOrWhiteSpace(arg))
            .Select(arg => arg.Trim())
            .ToArray();

        return new ModuleParameterDefinition(
            Name: parameter.Name?.Trim(),
            Type: normalizedType,
            Label: parameter.Label?.Trim(),
            DefaultValue: parameter.DefaultValue,
            Options: options,
            Inline: parameter.Inline ?? false,
            PopulateScript: parameter.PopulateScript?.Trim(),
            PopulateArgs: populateArgs);
    }

    private static Dictionary<string, int> LoadCategoryOrder(string modulesRoot, ICollection<CatalogMessage> messages)
    {
        var categoriesPath = Path.Combine(modulesRoot, CategoriesFileName);
        var order = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(categoriesPath))
        {
            messages.Add(new CatalogMessage(CatalogMessageLevel.Warning, "Category order file not found; using defaults.", categoriesPath));
            return order;
        }

        CategoriesRootDto? dto;
        try
        {
            var json = File.ReadAllText(categoriesPath, Encoding.UTF8);
            dto = JsonSerializer.Deserialize<CategoriesRootDto>(json, SerializerOptions);
        }
        catch (Exception ex)
        {
            messages.Add(new CatalogMessage(CatalogMessageLevel.Warning, $"Failed to parse category order file: {ex.Message}", categoriesPath));
            return order;
        }

        if (dto?.Categories is null)
        {
            messages.Add(new CatalogMessage(CatalogMessageLevel.Warning, "Category order file contains no categories; using defaults.", categoriesPath));
            return order;
        }

        foreach (var category in dto.Categories)
        {
            var categoryName = category.Name?.Trim();
            if (string.IsNullOrWhiteSpace(categoryName))
            {
                continue;
            }

            var categoryOrder = category.CategoryOrder ?? int.MaxValue;
            order[categoryName] = categoryOrder;
        }

        return order;
    }

    private static string BuildModuleId(string? manifestId, string name)
    {
        var source = string.IsNullOrWhiteSpace(manifestId) ? name : manifestId;
        var builder = new StringBuilder(source.Length);
        var previousDash = false;

        foreach (var character in source.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(character))
            {
                builder.Append(character);
                previousDash = false;
                continue;
            }

            if (previousDash)
            {
                continue;
            }

            builder.Append('-');
            previousDash = true;
        }

        var normalized = builder.ToString().Trim('-');
        return string.IsNullOrWhiteSpace(normalized) ? "module" : normalized;
    }

    private static bool IsUnderHelperDirectory(string modulesRoot, string manifestPath)
    {
        var relativePath = Path.GetRelativePath(modulesRoot, manifestPath);
        if (string.IsNullOrWhiteSpace(relativePath) || relativePath.StartsWith("..", StringComparison.Ordinal))
        {
            return false;
        }

        var segments = relativePath.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length <= 1)
        {
            return false;
        }

        // Ignore helper trees like modules\_shared\... from module catalog.
        return segments
            .Take(segments.Length - 1)
            .Any(segment => segment.StartsWith("_", StringComparison.Ordinal));
    }

    private sealed class CategoriesRootDto
    {
        public CategoryDto[]? Categories { get; init; }
    }

    private sealed class CategoryDto
    {
        public string? Name { get; init; }

        public int? CategoryOrder { get; init; }
    }

    private sealed class ModuleManifestDto
    {
        public string? Id { get; init; }

        public string? Name { get; init; }

        public string? Category { get; init; }

        public int? Order { get; init; }

        public string? Description { get; init; }

        public bool? RequiresAdmin { get; init; }

        public string? Shell { get; init; }

        public string? RunPath { get; init; }

        public ModuleParameterDto[]? Params { get; init; }
    }

    private sealed class ModuleParameterDto
    {
        public string? Name { get; init; }

        public string? Type { get; init; }

        public string? Label { get; init; }

        public JsonNode? DefaultValue { get; init; }

        public string[]? Options { get; init; }

        public bool? Inline { get; init; }

        public string? PopulateScript { get; init; }

        public string[]? PopulateArgs { get; init; }

        [JsonPropertyName("default")]
        public JsonNode? DefaultAlias
        {
            init => DefaultValue = value;
        }
    }
}
