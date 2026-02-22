using ITSwissArmyKnife.Core.Modules;
using System.Text.Json.Nodes;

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

    [Fact]
    public void Load_IgnoresManifestsUnderUnderscoreHelperDirectories()
    {
        using var sandbox = TestSandbox.Create();
        sandbox.WriteCategoriesJson("""{ "Categories": [ { "Name": "Connectivity", "CategoryOrder": 1 } ] }""");

        sandbox.WriteModule(
            @"Connectivity\Ping Test Simple",
            """
            {
              "name": "Ping Test Simple",
              "category": "Connectivity",
              "runPath": "run.ps1"
            }
            """,
            includeRunScript: true);

        sandbox.WriteModule(
            @"_shared\Internal Helper",
            """
            {
              "name": "Internal Helper",
              "category": "Connectivity",
              "runPath": "run.ps1"
            }
            """,
            includeRunScript: true);

        var catalog = new ModuleCatalogLoader().Load(sandbox.ModulesRoot);

        Assert.Single(catalog.Modules);
        Assert.Equal("Ping Test Simple", catalog.Modules[0].Name);
    }

    [Fact]
    public void Load_MapsPopulateScript_ForDynamicDropdownParameter()
    {
        using var sandbox = TestSandbox.Create();
        sandbox.WriteCategoriesJson("""{ "Categories": [ { "Name": "Connectivity", "CategoryOrder": 1 } ] }""");

        sandbox.WriteModule(
            @"Connectivity\Network Adapter Manager",
            """
            {
              "name": "Network Adapter Manager",
              "category": "Connectivity",
              "runPath": "run.ps1",
              "params": [
                {
                  "name": "SelectedAdapter",
                  "type": "dropdown",
                  "populateScript": "..\\..\\_shared\\get-adapters.ps1",
                  "populateArgs": [ "DiskNumber", "Operation" ]
                }
              ]
            }
            """,
            includeRunScript: true);

        var catalog = new ModuleCatalogLoader().Load(sandbox.ModulesRoot);

        var module = Assert.Single(catalog.Modules);
        var parameter = Assert.Single(module.Parameters);
        Assert.Equal("SelectedAdapter", parameter.Name);
        Assert.Equal("..\\..\\_shared\\get-adapters.ps1", parameter.PopulateScript);
        Assert.Equal(["DiskNumber", "Operation"], parameter.PopulateArgs);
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

public class ModuleExecutionRunnerTests
{
    [Fact]
    public async Task RunAsync_BindsLegacyAliasParameters_AndSkipsUnsupportedOnes()
    {
        using var sandbox = RunnerSandbox.Create();
        var scriptPath = sandbox.WriteScript(
            """
            param(
                [bool]$ShowHopStatus = $false,
                [bool]$OfflineMode = $false,
                [string]$OfflineWinDir = ""
            )
            Write-Output ("ShowHopStatus={0}" -f $ShowHopStatus)
            Write-Output ("OfflineMode={0}" -f $OfflineMode)
            Write-Output ("OfflineWinDir={0}" -f $OfflineWinDir)
            """);

        var module = CreateTestModule(scriptPath, id: "user-create");
        var output = new List<string>();
        var runner = new ModuleExecutionRunner();

        var result = await runner.RunAsync(
            module,
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["ShowHops"] = true,
                ["OfflineWindowsPath"] = @"C:\Offline\Windows",
                ["DisableAfterCreate"] = true
            },
            item => output.Add(item.Text),
            CancellationToken.None,
            TimeSpan.FromSeconds(30));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(output, line => line.Contains("ShowHopStatus=True", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(output, line => line.Contains("OfflineMode=True", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(output, line => line.Contains(@"OfflineWinDir=C:\Offline\Windows", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RunAsync_DoesNotPassManifestParameters_WhenScriptHasNoParamBlock()
    {
        using var sandbox = RunnerSandbox.Create();
        var scriptPath = sandbox.WriteScript("Write-Output \"ScriptWithoutParamBlockWorks\"");

        var module = CreateTestModule(scriptPath);
        var output = new List<string>();
        var runner = new ModuleExecutionRunner();

        var result = await runner.RunAsync(
            module,
            new Dictionary<string, object?> { ["AnyManifestParameter"] = "value" },
            item => output.Add(item.Text),
            CancellationToken.None,
            TimeSpan.FromSeconds(30));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(output, line => line.Contains("ScriptWithoutParamBlockWorks", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RunAsync_CoercesStringToBool_ForAttributeDeclaredBooleanParameter()
    {
        using var sandbox = RunnerSandbox.Create();
        var scriptPath = sandbox.WriteScript(
            """
            param(
                [Parameter()][bool]$Continuous = $false
            )
            Write-Output ("Continuous={0}" -f $Continuous)
            """);

        var module = CreateTestModule(
            scriptPath,
            [
                new ModuleParameterDefinition("Continuous", "checkbox", "Continuous", JsonValue.Create(false), [], false)
            ]);
        var output = new List<string>();
        var runner = new ModuleExecutionRunner();

        var result = await runner.RunAsync(
            module,
            new Dictionary<string, object?> { ["Continuous"] = "true" },
            item => output.Add(item.Text),
            CancellationToken.None,
            TimeSpan.FromSeconds(30));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(output, line => line.Contains("Continuous=True", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RunAsync_CoercesStringToSwitch_ForSwitchParameter()
    {
        using var sandbox = RunnerSandbox.Create();
        var scriptPath = sandbox.WriteScript(
            """
            param(
                [switch]$ExportCsv
            )
            Write-Output ("ExportCsv={0}" -f $ExportCsv.IsPresent)
            """);

        var module = CreateTestModule(
            scriptPath,
            [
                new ModuleParameterDefinition("ExportCsv", "checkbox", "ExportCsv", JsonValue.Create(false), [], false)
            ]);
        var output = new List<string>();
        var runner = new ModuleExecutionRunner();

        var result = await runner.RunAsync(
            module,
            new Dictionary<string, object?> { ["ExportCsv"] = "1" },
            item => output.Add(item.Text),
            CancellationToken.None,
            TimeSpan.FromSeconds(30));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(output, line => line.Contains("ExportCsv=True", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RunAsync_DoesNotForceOfflineMode_WhenOfflineWinDirIsEmpty_ForNonCreateUserModule()
    {
        using var sandbox = RunnerSandbox.Create();
        var scriptPath = sandbox.WriteScript(
            """
            param(
                [bool]$OfflineMode = $false,
                [string]$OfflineWinDir = ""
            )
            Write-Output ("OfflineMode={0}" -f $OfflineMode)
            Write-Output ("OfflineWinDir={0}" -f $OfflineWinDir)
            """);

        var module = CreateTestModule(scriptPath, id: "repair-sfc");
        var output = new List<string>();
        var runner = new ModuleExecutionRunner();

        var result = await runner.RunAsync(
            module,
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["OfflineMode"] = false,
                ["OfflineWinDir"] = ""
            },
            item => output.Add(item.Text),
            CancellationToken.None,
            TimeSpan.FromSeconds(30));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(output, line => line.Contains("OfflineMode=False", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RunAsync_SupportsWindowsPowerShellShellAlias()
    {
        using var sandbox = RunnerSandbox.Create();
        var scriptPath = sandbox.WriteScript("Write-Output \"AliasShellOk\"");

        var module = CreateTestModule(scriptPath, shell: "WindowsPowerShell");
        var output = new List<string>();
        var runner = new ModuleExecutionRunner();

        var result = await runner.RunAsync(
            module,
            new Dictionary<string, object?>(),
            item => output.Add(item.Text),
            CancellationToken.None,
            TimeSpan.FromSeconds(30));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(output, line => line.Contains("AliasShellOk", StringComparison.OrdinalIgnoreCase));
    }

    private static ModuleDefinition CreateTestModule(
        string scriptPath,
        IReadOnlyList<ModuleParameterDefinition>? parameters = null,
        string shell = "Pwsh",
        string id = "test-module")
    {
        var moduleDirectory = Path.GetDirectoryName(scriptPath)!;
        var runPath = Path.GetFileName(scriptPath);
        return new ModuleDefinition(
            Id: id,
            Name: "Test Module",
            Category: "Tests",
            CategoryOrder: 1,
            Order: 1,
            Description: "Runner test module",
            RequiresAdmin: false,
            Shell: shell,
            RunPath: runPath,
            ManifestPath: Path.Combine(moduleDirectory, "module.json"),
            ModuleDirectory: moduleDirectory,
            RunScriptPath: scriptPath,
            RunScriptExists: true,
            Parameters: parameters ?? Array.Empty<ModuleParameterDefinition>());
    }

    private sealed class RunnerSandbox : IDisposable
    {
        private RunnerSandbox(string rootPath)
        {
            RootPath = rootPath;
            Directory.CreateDirectory(RootPath);
        }

        public string RootPath { get; }

        public static RunnerSandbox Create()
        {
            var rootPath = Path.Combine(Path.GetTempPath(), $"itsak-runner-tests-{Guid.NewGuid():N}");
            return new RunnerSandbox(rootPath);
        }

        public string WriteScript(string scriptContent)
        {
            var scriptPath = Path.Combine(RootPath, "run.ps1");
            File.WriteAllText(scriptPath, scriptContent);
            return scriptPath;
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
