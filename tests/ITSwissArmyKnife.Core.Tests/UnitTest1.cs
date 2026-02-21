using ITSwissArmyKnife.Core.Modules;

namespace ITSwissArmyKnife.Core.Tests;

public class ModuleCatalogLoaderTests
{
    [Fact]
    public void Load_AppliesDefaultsAndSortsByCategoryOrderAndModuleOrder()
    {
        using var sandbox = TestSandbox.Create();
        sandbox.WriteCategoriesJson(
            """
            {
              "Categories": [
                { "Name": "Connectivity", "CategoryOrder": 1 },
                { "Name": "Storage", "CategoryOrder": 3 }
              ]
            }
            """);

        sandbox.WriteModule(
            @"Connectivity\Ping Test Simple",
            """
            {
              "name": "Ping Test Simple",
              "category": "Connectivity",
              "description": "Simple ping"
            }
            """,
            includeRunScript: true);

        sandbox.WriteModule(
            @"Storage\Disk Space",
            """
            {
              "Id": "disk-space",
              "Name": "Disk Space",
              "Category": "Storage",
              "Order": 7,
              "Shell": "Pwsh",
              "RunPath": "run.ps1"
            }
            """,
            includeRunScript: true);

        var catalog = new ModuleCatalogLoader().Load(sandbox.ModulesRoot);

        Assert.Equal(2, catalog.Modules.Count);
        Assert.Equal("Connectivity", catalog.Modules[0].Category);
        Assert.Equal("Storage", catalog.Modules[1].Category);

        var firstModule = catalog.Modules[0];
        Assert.Equal("ping-test-simple", firstModule.Id);
        Assert.Equal("run.ps1", firstModule.RunPath);
        Assert.Equal("Pwsh", firstModule.Shell);
        Assert.True(firstModule.RunScriptExists);
        Assert.Empty(catalog.Messages);
    }

    [Fact]
    public void Load_RecordsErrorAndSkipsInvalidManifest()
    {
        using var sandbox = TestSandbox.Create();
        sandbox.WriteCategoriesJson("""{ "Categories": [] }""");

        sandbox.WriteModule(
            @"Connectivity\Broken Module",
            """
            {
              "category": "Connectivity",
              "Order": 1
            }
            """,
            includeRunScript: true);

        var catalog = new ModuleCatalogLoader().Load(sandbox.ModulesRoot);

        Assert.Empty(catalog.Modules);
        var error = Assert.Single(catalog.Messages);
        Assert.Equal(CatalogMessageLevel.Error, error.Level);
    }

    [Fact]
    public void Load_RecordsWarningWhenRunScriptIsMissing()
    {
        using var sandbox = TestSandbox.Create();
        sandbox.WriteCategoriesJson("""{ "Categories": [ { "Name": "Connectivity", "CategoryOrder": 1 } ] }""");

        sandbox.WriteModule(
            @"Connectivity\Ping Test Advanced",
            """
            {
              "name": "Ping Test Advanced",
              "category": "Connectivity",
              "runPath": "run.ps1"
            }
            """,
            includeRunScript: false);

        var catalog = new ModuleCatalogLoader().Load(sandbox.ModulesRoot);

        Assert.Single(catalog.Modules);
        var warning = Assert.Single(catalog.Messages);
        Assert.Equal(CatalogMessageLevel.Warning, warning.Level);
        Assert.False(catalog.Modules[0].RunScriptExists);
    }

    private sealed class TestSandbox : IDisposable
    {
        private TestSandbox(string rootPath)
        {
            RootPath = rootPath;
            ModulesRoot = Path.Combine(rootPath, "modules");
            Directory.CreateDirectory(ModulesRoot);
        }

        public string RootPath { get; }

        public string ModulesRoot { get; }

        public static TestSandbox Create()
        {
            var rootPath = Path.Combine(Path.GetTempPath(), $"itsak-tests-{Guid.NewGuid():N}");
            return new TestSandbox(rootPath);
        }

        public void WriteCategoriesJson(string json)
        {
            File.WriteAllText(Path.Combine(ModulesRoot, "categories.json"), json);
        }

        public void WriteModule(string relativeModulePath, string moduleJson, bool includeRunScript)
        {
            var moduleDirectory = Path.Combine(ModulesRoot, relativeModulePath);
            Directory.CreateDirectory(moduleDirectory);
            File.WriteAllText(Path.Combine(moduleDirectory, "module.json"), moduleJson);

            if (includeRunScript)
            {
                File.WriteAllText(Path.Combine(moduleDirectory, "run.ps1"), "Write-Output 'ok'");
            }
        }

        public void Dispose()
        {
            if (Directory.Exists(RootPath))
            {
                Directory.Delete(RootPath, recursive: true);
            }
        }
    }
}
