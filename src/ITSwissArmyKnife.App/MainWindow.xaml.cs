using ITSwissArmyKnife.Core.Modules;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;

namespace ITSwissArmyKnife.App;

public partial class MainWindow : Window
{
    private const string ModulesRootVariableName = "ITSAK_MODULES_ROOT";

    private readonly ModuleExecutionRunner _executionRunner = new();
    private readonly ObservableCollection<string> _executionOutput = [];
    private readonly ObservableCollection<string> _diagnostics = [];
    private readonly Dictionary<string, FrameworkElement> _parameterEditors = new(StringComparer.OrdinalIgnoreCase);

    private IReadOnlyList<ModuleDefinition> _loadedModules = Array.Empty<ModuleDefinition>();
    private CancellationTokenSource? _executionCancellation;

    public MainWindow()
    {
        InitializeComponent();

        ExecutionOutputListBox.ItemsSource = _executionOutput;
        DiagnosticsListBox.ItemsSource = _diagnostics;

        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        LoadModules();
    }

    private void LoadModules()
    {
        var modulesRoot = ResolveModulesRoot();
        if (modulesRoot is null)
        {
            StatusText.Text = "No modules folder found. Set ITSAK_MODULES_ROOT to continue.";
            ModulesRootText.Text = "Modules root: not found (expected env var ITSAK_MODULES_ROOT or sibling legacy repo).";

            _loadedModules = Array.Empty<ModuleDefinition>();
            ModulesDataGrid.ItemsSource = _loadedModules;
            ManagerModulesDataGrid.ItemsSource = _loadedModules;

            _diagnostics.Clear();
            _diagnostics.Add("[ERROR] Could not resolve modules directory.");
            _diagnostics.Add("Set environment variable ITSAK_MODULES_ROOT to a valid modules folder path.");
            ManagerStatusText.Text = "Module manager unavailable until modules path is configured.";

            ResetSelectionUI();
            return;
        }

        ModulesRootText.Text = $"Modules root: {modulesRoot}";

        ModuleCatalog catalog;
        try
        {
            catalog = new ModuleCatalogLoader().Load(modulesRoot);
        }
        catch (Exception ex)
        {
            StatusText.Text = "Failed to load module catalog.";
            _loadedModules = Array.Empty<ModuleDefinition>();
            ModulesDataGrid.ItemsSource = _loadedModules;
            ManagerModulesDataGrid.ItemsSource = _loadedModules;

            _diagnostics.Clear();
            _diagnostics.Add($"[ERROR] {ex.Message}");
            ManagerStatusText.Text = "Module manager unavailable.";

            ResetSelectionUI();
            return;
        }

        _loadedModules = catalog.Modules;
        ModulesDataGrid.ItemsSource = _loadedModules;
        ManagerModulesDataGrid.ItemsSource = _loadedModules;

        _diagnostics.Clear();
        if (catalog.Messages.Count == 0)
        {
            _diagnostics.Add("No diagnostics.");
        }
        else
        {
            foreach (var message in catalog.Messages)
            {
                _diagnostics.Add($"[{message.Level}] {message.Message} ({message.SourcePath})");
            }
        }

        var missingScriptCount = _loadedModules.Count(module => !module.RunScriptExists);
        var categoryCount = _loadedModules.Select(module => module.Category).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        StatusText.Text = $"Loaded {_loadedModules.Count} modules across {categoryCount} categories. Missing scripts: {missingScriptCount}.";
        ManagerStatusText.Text = "Select a module to manage.";

        if (_loadedModules.Count > 0)
        {
            ModulesDataGrid.SelectedIndex = 0;
            ManagerModulesDataGrid.SelectedIndex = 0;
        }
        else
        {
            ResetSelectionUI();
        }
    }

    private async void RunButton_Click(object sender, RoutedEventArgs e)
    {
        if (_executionCancellation is not null)
        {
            return;
        }

        if (ModulesDataGrid.SelectedItem is not ModuleDefinition module)
        {
            StatusText.Text = "Select a module first.";
            return;
        }

        var parameters = CollectUserParameters(module);
        var timeout = ResolveTimeout();

        _executionOutput.Clear();
        AppendOutput($"Starting module: {module.Name}");
        AppendOutput($"Script: {module.RunScriptPath}");
        AppendOutput($"Timeout: {timeout.TotalMinutes:N0} minute(s)");

        _executionCancellation = new CancellationTokenSource();
        SetExecutionUiState(isRunning: true);

        try
        {
            var result = await _executionRunner.RunAsync(
                module,
                parameters,
                output =>
                {
                    _ = Dispatcher.InvokeAsync(() =>
                    {
                        var level = output.IsError ? "ERR" : "OUT";
                        _executionOutput.Add($"[{output.Timestamp:HH:mm:ss}] {level} {output.Text}");
                        ExecutionOutputListBox.ScrollIntoView(_executionOutput.LastOrDefault());
                    });
                },
                _executionCancellation.Token,
                timeout);

            var duration = result.FinishedAt - result.StartedAt;
            var endMessage = result.TimedOut
                ? $"Execution timed out. Exit code {result.ExitCode}."
                : result.WasCanceled
                    ? $"Execution canceled. Exit code {result.ExitCode}."
                    : $"Execution finished with exit code {result.ExitCode}.";

            AppendOutput($"{endMessage} Duration: {duration.TotalSeconds:N1}s");
            StatusText.Text = endMessage;

            var logFile = PersistExecutionLog(module, parameters, timeout, result);
            AppendOutput($"Saved log: {logFile}");
        }
        catch (Exception ex)
        {
            AppendOutput($"ERROR {ex.Message}");
            StatusText.Text = "Execution failed.";
        }
        finally
        {
            _executionCancellation?.Dispose();
            _executionCancellation = null;
            SetExecutionUiState(isRunning: false);
        }
    }

    private void StopButton_Click(object sender, RoutedEventArgs e)
    {
        if (_executionCancellation is null)
        {
            return;
        }

        AppendOutput("Stop requested.");
        _executionCancellation.Cancel();
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        if (_executionCancellation is not null)
        {
            StatusText.Text = "Cannot refresh while a module is running.";
            return;
        }

        LoadModules();
    }

    private void ClearOutputButton_Click(object sender, RoutedEventArgs e)
    {
        _executionOutput.Clear();
    }

    private void ModulesDataGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ModulesDataGrid.SelectedItem is not ModuleDefinition module)
        {
            ResetSelectionUI();
            return;
        }

        SelectedModuleDetailsText.Text = BuildModuleDetails(module);
        BuildParameterEditor(module);
    }

    private void ManagerModulesDataGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ManagerModulesDataGrid.SelectedItem is not ModuleDefinition module)
        {
            ManagerStatusText.Text = "Select a module to manage.";
            return;
        }

        ManagerStatusText.Text = $"Selected: {module.Category} / {module.Name} | Manifest: {module.ManifestPath}";
    }

    private void OpenModuleFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (ManagerModulesDataGrid.SelectedItem is not ModuleDefinition module)
        {
            ManagerStatusText.Text = "Select a module first.";
            return;
        }

        if (!Directory.Exists(module.ModuleDirectory))
        {
            ManagerStatusText.Text = "Module directory was not found on disk.";
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"\"{module.ModuleDirectory}\"",
            UseShellExecute = true
        });
    }

    private void BuildParameterEditor(ModuleDefinition module)
    {
        ParametersPanel.Children.Clear();
        _parameterEditors.Clear();

        var addedEditableParameter = false;

        foreach (var parameter in module.Parameters)
        {
            var type = parameter.Type?.Trim() ?? string.Empty;

            if (type.Equals("separator", StringComparison.OrdinalIgnoreCase))
            {
                var separatorHost = new StackPanel { Margin = new Thickness(0, 4, 0, 8) };
                if (!string.IsNullOrWhiteSpace(parameter.Label))
                {
                    separatorHost.Children.Add(new TextBlock
                    {
                        Text = parameter.Label,
                        FontWeight = FontWeights.SemiBold,
                        Margin = new Thickness(0, 0, 0, 4)
                    });
                }

                separatorHost.Children.Add(new Separator());
                ParametersPanel.Children.Add(separatorHost);
                continue;
            }

            if (type.Equals("info", StringComparison.OrdinalIgnoreCase))
            {
                var infoText = ConvertDefaultNodeToString(parameter.DefaultValue);
                if (!string.IsNullOrWhiteSpace(infoText))
                {
                    ParametersPanel.Children.Add(new TextBlock
                    {
                        Text = infoText,
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 0, 0, 8),
                        Foreground = System.Windows.Media.Brushes.DimGray
                    });
                }

                continue;
            }

            if (string.IsNullOrWhiteSpace(parameter.Name))
            {
                continue;
            }

            addedEditableParameter = true;

            var host = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            host.Children.Add(new TextBlock
            {
                Text = $"{parameter.Label ?? parameter.Name} ({parameter.Type})",
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 4)
            });

            var editor = CreateEditorControl(parameter);
            host.Children.Add(editor);

            ParametersPanel.Children.Add(host);
            _parameterEditors[parameter.Name] = editor;
        }

        if (!addedEditableParameter)
        {
            ParametersPanel.Children.Add(new TextBlock
            {
                Text = "This module has no editable parameters.",
                Foreground = System.Windows.Media.Brushes.DimGray
            });
        }
    }

    private static FrameworkElement CreateEditorControl(ModuleParameterDefinition parameter)
    {
        var type = parameter.Type?.Trim() ?? string.Empty;

        if (type.Equals("checkbox", StringComparison.OrdinalIgnoreCase))
        {
            return new CheckBox
            {
                IsChecked = ConvertDefaultNodeToBool(parameter.DefaultValue),
                MinWidth = 220
            };
        }

        if (type.Equals("dropdown", StringComparison.OrdinalIgnoreCase))
        {
            var comboBox = new ComboBox
            {
                MinWidth = 220,
                ItemsSource = parameter.Options
            };

            var defaultText = ConvertDefaultNodeToString(parameter.DefaultValue);
            if (!string.IsNullOrWhiteSpace(defaultText) && parameter.Options.Contains(defaultText, StringComparer.OrdinalIgnoreCase))
            {
                comboBox.SelectedItem = parameter.Options.First(option => option.Equals(defaultText, StringComparison.OrdinalIgnoreCase));
            }
            else if (parameter.Options.Count > 0)
            {
                comboBox.SelectedIndex = 0;
            }

            return comboBox;
        }

        return new TextBox
        {
            Text = ConvertDefaultNodeToString(parameter.DefaultValue) ?? string.Empty,
            MinWidth = 220
        };
    }

    private Dictionary<string, object?> CollectUserParameters(ModuleDefinition module)
    {
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        foreach (var parameter in module.Parameters)
        {
            if (string.IsNullOrWhiteSpace(parameter.Name) || ShouldSkipParameter(parameter.Type))
            {
                continue;
            }

            if (!_parameterEditors.TryGetValue(parameter.Name, out var editor))
            {
                values[parameter.Name] = ConvertDefaultNode(parameter.DefaultValue);
                continue;
            }

            values[parameter.Name] = editor switch
            {
                CheckBox checkBox => checkBox.IsChecked ?? false,
                ComboBox comboBox => comboBox.SelectedItem?.ToString() ?? comboBox.Text,
                TextBox textBox => textBox.Text,
                _ => ConvertDefaultNode(parameter.DefaultValue)
            };
        }

        return values;
    }

    private static bool ShouldSkipParameter(string type)
    {
        return type.Equals("info", StringComparison.OrdinalIgnoreCase)
            || type.Equals("separator", StringComparison.OrdinalIgnoreCase);
    }

    private static object? ConvertDefaultNode(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        if (node is JsonValue value)
        {
            if (value.TryGetValue<bool>(out var booleanValue))
            {
                return booleanValue;
            }

            if (value.TryGetValue<int>(out var intValue))
            {
                return intValue;
            }

            if (value.TryGetValue<long>(out var longValue))
            {
                return longValue;
            }

            if (value.TryGetValue<double>(out var doubleValue))
            {
                return doubleValue;
            }

            if (value.TryGetValue<string>(out var stringValue))
            {
                return stringValue;
            }
        }

        if (node is JsonArray array)
        {
            return string.Join(",", array.Select(element => element?.ToJsonString() ?? string.Empty));
        }

        return node.ToJsonString();
    }

    private static string? ConvertDefaultNodeToString(JsonNode? node)
    {
        return ConvertDefaultNode(node)?.ToString();
    }

    private static bool ConvertDefaultNodeToBool(JsonNode? node)
    {
        var value = ConvertDefaultNode(node);
        return value switch
        {
            bool boolValue => boolValue,
            string stringValue when bool.TryParse(stringValue, out var parsed) => parsed,
            _ => false
        };
    }

    private static string BuildModuleDetails(ModuleDefinition module)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"Category: {module.Category}");
        builder.AppendLine($"Name: {module.Name}");
        builder.AppendLine($"Id: {module.Id}");
        builder.AppendLine($"Order: {module.Order}");
        builder.AppendLine($"Requires Admin: {module.RequiresAdmin}");
        builder.AppendLine($"Shell: {module.Shell}");
        builder.AppendLine($"Run Path: {module.RunPath}");
        builder.AppendLine($"Run Script Exists: {module.RunScriptExists}");
        builder.AppendLine($"Parameters: {module.Parameters.Count}");
        return builder.ToString();
    }

    private TimeSpan ResolveTimeout()
    {
        const int defaultMinutes = 20;

        if (int.TryParse(TimeoutMinutesTextBox.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var minutes)
            && minutes is >= 1 and <= 240)
        {
            return TimeSpan.FromMinutes(minutes);
        }

        TimeoutMinutesTextBox.Text = defaultMinutes.ToString(CultureInfo.InvariantCulture);
        return TimeSpan.FromMinutes(defaultMinutes);
    }

    private string PersistExecutionLog(
        ModuleDefinition module,
        IReadOnlyDictionary<string, object?> parameters,
        TimeSpan timeout,
        ModuleExecutionResult result)
    {
        var dayFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ITSwissArmyKnife.App",
            "logs",
            DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture));

        Directory.CreateDirectory(dayFolder);

        var safeModuleId = SanitizeFileName(module.Id);
        var filePath = Path.Combine(dayFolder, $"{DateTime.Now:HHmmss}_{safeModuleId}.log");

        var lines = new List<string>
        {
            $"Module: {module.Name}",
            $"Category: {module.Category}",
            $"Id: {module.Id}",
            $"Manifest: {module.ManifestPath}",
            $"Script: {module.RunScriptPath}",
            $"TimeoutMinutes: {timeout.TotalMinutes:N0}",
            $"StartedAtUtc: {result.StartedAt:O}",
            $"FinishedAtUtc: {result.FinishedAt:O}",
            $"ExitCode: {result.ExitCode}",
            $"Canceled: {result.WasCanceled}",
            $"TimedOut: {result.TimedOut}",
            "Parameters:"
        };

        foreach (var pair in parameters)
        {
            lines.Add($"  - {pair.Key} = {pair.Value}");
        }

        lines.Add("Output:");
        lines.AddRange(_executionOutput);

        File.WriteAllLines(filePath, lines);
        return filePath;
    }

    private static string SanitizeFileName(string value)
    {
        var invalidChars = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            builder.Append(invalidChars.Contains(character) ? '_' : character);
        }

        return string.IsNullOrWhiteSpace(builder.ToString()) ? "module" : builder.ToString();
    }

    private void AppendOutput(string message)
    {
        _executionOutput.Add($"[{DateTimeOffset.Now:HH:mm:ss}] {message}");
        ExecutionOutputListBox.ScrollIntoView(_executionOutput.LastOrDefault());
    }

    private void SetExecutionUiState(bool isRunning)
    {
        RunButton.IsEnabled = !isRunning;
        StopButton.IsEnabled = isRunning;
        RefreshButton.IsEnabled = !isRunning;
        ClearOutputButton.IsEnabled = !isRunning;
        ModulesDataGrid.IsEnabled = !isRunning;
        ManagerModulesDataGrid.IsEnabled = !isRunning;
        OpenModuleFolderButton.IsEnabled = !isRunning;
    }

    private void ResetSelectionUI()
    {
        SelectedModuleDetailsText.Text = "Select a module to view details.";
        ParametersPanel.Children.Clear();
        _parameterEditors.Clear();
    }

    private static string? ResolveModulesRoot()
    {
        var fromEnvironment = Environment.GetEnvironmentVariable(ModulesRootVariableName);
        if (!string.IsNullOrWhiteSpace(fromEnvironment) && Directory.Exists(fromEnvironment))
        {
            return Path.GetFullPath(fromEnvironment);
        }

        var repoRoot = FindDirectoryContaining("ITSwissArmyKnife.App.sln");
        if (repoRoot is null)
        {
            return null;
        }

        var siblingLegacyModules = Path.GetFullPath(Path.Combine(repoRoot.FullName, "..", "IT Swiss-Army Knife", "modules"));
        return Directory.Exists(siblingLegacyModules)
            ? siblingLegacyModules
            : null;
    }

    private static DirectoryInfo? FindDirectoryContaining(string markerFileName)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, markerFileName)))
            {
                return directory;
            }

            directory = directory.Parent;
        }

        return null;
    }
}
