using ITSwissArmyKnife.Core.Modules;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Microsoft.Win32;

namespace ITSwissArmyKnife.App;

public partial class MainWindow : Window
{
    private const string ModulesRootVariableName = "ITSAK_MODULES_ROOT";
    private const int DynamicOptionsTimeoutMilliseconds = 20_000;
    private const string DynamicOptionsLoadingText = "Loading...";
    private const string DynamicOptionsUnavailableText = "(No options available)";
    private const string ProgressMarkerToken = "PROGRESS:";
    private static readonly Regex ProgressMarkerRegex = new(@"\bPROGRESS\s*:", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LeadingProgressValueRegex = new(@"^\s*(?<value>\d{1,3})", RegexOptions.Compiled);
    private static readonly Brush OutputDefaultBrush = Brushes.Gainsboro;
    private static readonly Brush OutputInfoBrush = Brushes.LightSkyBlue;
    private static readonly Brush OutputStatusBrush = Brushes.Silver;
    private static readonly Brush OutputWarningBrush = Brushes.Khaki;
    private static readonly Brush OutputSuccessBrush = Brushes.LightGreen;
    private static readonly Brush OutputErrorBrush = Brushes.LightCoral;
    private static readonly Brush OutputWhatIfBrush = Brushes.SandyBrown;

    private readonly ModuleExecutionRunner _executionRunner = new();
    private readonly ObservableCollection<ExecutionOutputEntry> _executionOutput = [];
    private readonly ObservableCollection<string> _diagnostics = [];
    private readonly ObservableCollection<CategoryItem> _categories = [];
    private readonly Dictionary<string, FrameworkElement> _parameterEditors = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ManagerCategoryRecord> _managerCategories = [];

    private IReadOnlyList<ModuleDefinition> _loadedModules = Array.Empty<ModuleDefinition>();
    private ModuleDefinition? _selectedModule;
    private CancellationTokenSource? _executionCancellation;
    private bool _hasProgressUpdates;
    private bool _isRefreshingDynamicDropdowns;
    private string? _modulesRootOverride;
    private string? _currentModulesRoot;
    private object? _managerSelectedItem;
    private bool _managerHasChanges;
    private TextBox? _managerNameEditor;
    private TextBox? _managerOrderEditor;
    private ComboBox? _managerCategoryEditor;
    private TextBox? _managerDescriptionEditor;

    public MainWindow()
    {
        InitializeComponent();

        ExecutionOutputListBox.ItemsSource = _executionOutput;
        DiagnosticsListBox.ItemsSource = _diagnostics;
        ModuleTreeView.ItemsSource = _categories;
        SetProgressIdle();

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
            _currentModulesRoot = null;

            _loadedModules = Array.Empty<ModuleDefinition>();
            _categories.Clear();

            _diagnostics.Clear();
            _diagnostics.Add("[ERROR] Could not resolve modules directory.");
            _diagnostics.Add("Set environment variable ITSAK_MODULES_ROOT to a valid modules folder path.");
            ManagerStatusText.Text = "Module manager unavailable until modules path is configured.";
            ManagerModulesPathTextBox.Text = "Select modules folder...";
            ClearManagerWorkspace();

            ResetSelectionUI();
            return;
        }

        _currentModulesRoot = modulesRoot;
        ManagerModulesPathTextBox.Text = modulesRoot;

        ModuleCatalog catalog;
        try
        {
            catalog = new ModuleCatalogLoader().Load(modulesRoot);
        }
        catch (Exception ex)
        {
            StatusText.Text = "Failed to load module catalog.";
            _currentModulesRoot = null;
            _loadedModules = Array.Empty<ModuleDefinition>();
            _categories.Clear();

            _diagnostics.Clear();
            _diagnostics.Add($"[ERROR] {ex.Message}");
            ManagerStatusText.Text = "Module manager unavailable.";
            ClearManagerWorkspace();

            ResetSelectionUI();
            return;
        }

        _loadedModules = catalog.Modules;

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

        RebuildModuleTree();
        InitializeManagerWorkspace(modulesRoot, catalog.Modules);

        var missingScriptCount = _loadedModules.Count(module => !module.RunScriptExists);
        var categoryCount = _loadedModules.Select(module => module.Category).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        StatusText.Text = $"Loaded {_loadedModules.Count} modules across {categoryCount} categories. Missing scripts: {missingScriptCount}.";
        ManagerStatusText.Text = _managerCategories.Count == 0
            ? "No categories/modules found."
            : "Select a category or module to edit.";
    }

    private void RebuildModuleTree()
    {
        _categories.Clear();

        var groupedCategories = _loadedModules
            .GroupBy(module => module.Category, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Min(module => module.CategoryOrder))
            .ThenBy(group => group.Key, StringComparer.OrdinalIgnoreCase);

        foreach (var categoryGroup in groupedCategories)
        {
            var category = new CategoryItem(
                name: categoryGroup.First().Category,
                order: categoryGroup.Min(module => module.CategoryOrder))
            {
                IsExpanded = true
            };

            foreach (var module in categoryGroup
                .OrderBy(module => module.Order)
                .ThenBy(module => module.Name, StringComparer.OrdinalIgnoreCase))
            {
                category.Modules.Add(new ModuleTreeItem(module));
            }

            _categories.Add(category);
        }

        ResetSelectionUI();
    }

    private void ModuleTreeView_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        switch (e.NewValue)
        {
            case ModuleTreeItem moduleTreeItem:
                SelectModule(moduleTreeItem.Module);
                break;
            case CategoryItem category:
                _selectedModule = null;
                SelectedModuleHeaderText.Text = $"Category: {category.Name}. Select a module to preview its description.";
                ParametersPanel.Children.Clear();
                _parameterEditors.Clear();
                break;
            default:
                ResetSelectionUI();
                break;
        }
    }

    private void SelectModule(ModuleDefinition module)
    {
        _selectedModule = module;
        SelectedModuleHeaderText.Text = string.IsNullOrWhiteSpace(module.Description)
            ? "No description provided for this module."
            : module.Description.Trim();
        BuildParameterEditor(module);
        ScrollParametersToTop();
    }

    private async void RunButton_Click(object sender, RoutedEventArgs e)
    {
        if (_executionCancellation is not null)
        {
            return;
        }

        if (_selectedModule is not ModuleDefinition module)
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
        PrepareProgressForRun();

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
                        if (TryHandleProgressLine(output.Text))
                        {
                            return;
                        }

                        AppendProcessOutput(output.Text, output.IsError, output.Timestamp);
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
            FinalizeProgress(result);

            var logFile = PersistExecutionLog(module, parameters, timeout, result);
            AppendOutput($"Saved log: {logFile}");
        }
        catch (Exception ex)
        {
            AppendOutput($"ERROR {ex.Message}");
            StatusText.Text = "Execution failed.";
            ExecutionProgressBar.IsIndeterminate = false;
            ExecutionProgressText.Text = "Failed";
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

    private void CopyOutputButton_Click(object sender, RoutedEventArgs e)
    {
        CopyOutputToClipboard(selectedOnly: false);
    }

    private void CopyOutputSelectedMenuItem_Click(object sender, RoutedEventArgs e)
    {
        CopyOutputToClipboard(selectedOnly: true);
    }

    private void CopyOutputAllMenuItem_Click(object sender, RoutedEventArgs e)
    {
        CopyOutputToClipboard(selectedOnly: false);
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
                // Description/info is shown in the top description area.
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
                Text = parameter.Label ?? parameter.Name,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 4)
            });

            var editor = CreateEditorControl(module, parameter);
            host.Children.Add(editor);

            ParametersPanel.Children.Add(host);
            var trackedEditor = ResolveTrackedEditor(editor);
            _parameterEditors[parameter.Name] = trackedEditor;
            WireParameterEditorChanged(module, parameter, trackedEditor);
        }

        if (!addedEditableParameter)
        {
            ParametersPanel.Children.Add(new TextBlock
            {
                Text = "This module has no editable parameters.",
                Foreground = System.Windows.Media.Brushes.DimGray
            });
        }

        RefreshDynamicDropdownsForModule(module);
    }

    private FrameworkElement CreateEditorControl(ModuleDefinition module, ModuleParameterDefinition parameter)
    {
        var type = parameter.Type?.Trim() ?? string.Empty;
        var defaultText = ConvertDefaultNodeToString(parameter.DefaultValue) ?? string.Empty;

        if (type.Equals("folder", StringComparison.OrdinalIgnoreCase))
        {
            return CreatePathPickerEditor(
                defaultText,
                currentPath => ShowFolderPicker(currentPath),
                () => RefreshDependentDynamicDropdowns(module, parameter.Name ?? string.Empty));
        }

        if (type.Equals("file", StringComparison.OrdinalIgnoreCase))
        {
            return CreatePathPickerEditor(
                defaultText,
                currentPath => ShowFilePicker(currentPath),
                () => RefreshDependentDynamicDropdowns(module, parameter.Name ?? string.Empty));
        }

        if (type.Equals("drive", StringComparison.OrdinalIgnoreCase))
        {
            var comboBox = new ComboBox
            {
                MinWidth = 220,
                IsEditable = true,
                VerticalContentAlignment = VerticalAlignment.Center
            };

            var driveOptions = ResolveDriveOptions(parameter);
            comboBox.ItemsSource = driveOptions;

            if (!string.IsNullOrWhiteSpace(defaultText))
            {
                var normalizedDefault = NormalizeDriveValue(defaultText) ?? defaultText.Trim();
                if (driveOptions.Contains(normalizedDefault, StringComparer.OrdinalIgnoreCase))
                {
                    comboBox.SelectedItem = driveOptions.First(option =>
                        option.Equals(normalizedDefault, StringComparison.OrdinalIgnoreCase));
                }
                else
                {
                    comboBox.Text = normalizedDefault;
                }
            }

            return comboBox;
        }

        if (type.Equals("checkbox", StringComparison.OrdinalIgnoreCase))
        {
            var toggle = new ToggleButton
            {
                IsChecked = ConvertDefaultNodeToBool(parameter.DefaultValue),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center
            };

            if (TryFindResource("ParameterToggleSwitchStyle") is Style toggleStyle)
            {
                toggle.Style = toggleStyle;
            }

            return toggle;
        }

        if (type.Equals("dropdown", StringComparison.OrdinalIgnoreCase))
        {
            var comboBox = new ComboBox
            {
                MinWidth = 220,
                IsEditable = false,
                VerticalContentAlignment = VerticalAlignment.Center
            };

            if (!string.IsNullOrWhiteSpace(parameter.PopulateScript))
            {
                comboBox.ItemsSource = new[] { DynamicOptionsLoadingText };
                comboBox.SelectedIndex = 0;
                comboBox.IsEnabled = false;
            }
            else
            {
                var options = ResolveDropdownOptions(module, parameter, CollectUserParameters(module));
                comboBox.ItemsSource = options;
                var defaultOptionText = ConvertDefaultNodeToString(parameter.DefaultValue);
                if (!string.IsNullOrWhiteSpace(defaultOptionText) && options.Contains(defaultOptionText, StringComparer.OrdinalIgnoreCase))
                {
                    comboBox.SelectedItem = options.First(option => option.Equals(defaultOptionText, StringComparison.OrdinalIgnoreCase));
                }
                else if (options.Count > 0)
                {
                    comboBox.SelectedIndex = 0;
                }
            }

            return comboBox;
        }

        return new TextBox
        {
            Text = defaultText,
            MinWidth = 220
        };
    }

    private static FrameworkElement ResolveTrackedEditor(FrameworkElement editor)
    {
        return editor.Tag as FrameworkElement ?? editor;
    }

    private FrameworkElement CreatePathPickerEditor(
        string initialText,
        Func<string?, string?> browseHandler,
        Action? onValueSelected)
    {
        var textBox = new TextBox
        {
            Text = initialText,
            MinWidth = 220,
            VerticalContentAlignment = VerticalAlignment.Center
        };

        var browseButton = new Button
        {
            Content = "Browse...",
            MinWidth = 96,
            MinHeight = 30,
            Height = 30,
            FontSize = 12,
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        browseButton.Click += (_, _) =>
        {
            var selectedPath = browseHandler(textBox.Text);
            if (string.IsNullOrWhiteSpace(selectedPath))
            {
                return;
            }

            textBox.Text = selectedPath;
            onValueSelected?.Invoke();
        };

        var host = new Grid();
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        host.Children.Add(textBox);
        Grid.SetColumn(browseButton, 1);
        host.Children.Add(browseButton);

        // Keep value tracking on the actual input control.
        host.Tag = textBox;
        return host;
    }

    private static string? ShowFolderPicker(string? currentPath)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select folder",
            Multiselect = false
        };

        if (!string.IsNullOrWhiteSpace(currentPath) && Directory.Exists(currentPath))
        {
            dialog.InitialDirectory = currentPath;
            dialog.FolderName = currentPath;
        }

        return dialog.ShowDialog() == true
            ? dialog.FolderName
            : null;
    }

    private static string? ShowFilePicker(string? currentPath)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Select file",
            Filter = "All files (*.*)|*.*",
            AddExtension = false,
            OverwritePrompt = false,
            CheckPathExists = true,
            RestoreDirectory = true
        };

        if (!string.IsNullOrWhiteSpace(currentPath))
        {
            var directory = Path.GetDirectoryName(currentPath);
            if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
            {
                dialog.InitialDirectory = directory;
            }

            var fileName = Path.GetFileName(currentPath);
            if (!string.IsNullOrWhiteSpace(fileName))
            {
                dialog.FileName = fileName;
            }
        }

        return dialog.ShowDialog() == true
            ? dialog.FileName
            : null;
    }

    private void WireParameterEditorChanged(ModuleDefinition module, ModuleParameterDefinition parameter, FrameworkElement editor)
    {
        if (string.IsNullOrWhiteSpace(parameter.Name))
        {
            return;
        }

        switch (editor)
        {
            case ComboBox comboBox:
                comboBox.SelectionChanged += (_, _) => RefreshDependentDynamicDropdowns(module, parameter.Name);
                break;
            case ToggleButton toggleButton:
                toggleButton.Checked += (_, _) => RefreshDependentDynamicDropdowns(module, parameter.Name);
                toggleButton.Unchecked += (_, _) => RefreshDependentDynamicDropdowns(module, parameter.Name);
                break;
            case TextBox textBox:
                textBox.LostFocus += (_, _) => RefreshDependentDynamicDropdowns(module, parameter.Name);
                break;
        }
    }

    private async void RefreshDependentDynamicDropdowns(ModuleDefinition module, string changedParameterName)
    {
        if (_isRefreshingDynamicDropdowns || string.IsNullOrWhiteSpace(changedParameterName))
        {
            return;
        }

        var dependentParameters = module.Parameters
            .Where(parameter =>
                !string.IsNullOrWhiteSpace(parameter.Name)
                && parameter.Type.Equals("dropdown", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(parameter.PopulateScript)
                && (parameter.PopulateArgs ?? Array.Empty<string>())
                    .Any(arg => arg.Equals(changedParameterName, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        if (dependentParameters.Length == 0)
        {
            return;
        }

        _isRefreshingDynamicDropdowns = true;
        try
        {
            var currentValues = CollectUserParameters(module);
            foreach (var dependentParameter in dependentParameters)
            {
                if (!_parameterEditors.TryGetValue(dependentParameter.Name!, out var editor) || editor is not ComboBox comboBox)
                {
                    continue;
                }

                await PopulateDynamicDropdownOptionsAsync(module, dependentParameter, comboBox, currentValues);
                currentValues[dependentParameter.Name!] = comboBox.SelectedItem?.ToString() ?? comboBox.Text;
            }
        }
        finally
        {
            _isRefreshingDynamicDropdowns = false;
        }
    }

    private async void RefreshDynamicDropdownsForModule(ModuleDefinition module)
    {
        if (_isRefreshingDynamicDropdowns)
        {
            return;
        }

        var dynamicDropdownParameters = module.Parameters
            .Where(parameter =>
                !string.IsNullOrWhiteSpace(parameter.Name)
                && parameter.Type.Equals("dropdown", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(parameter.PopulateScript))
            .ToArray();
        if (dynamicDropdownParameters.Length == 0)
        {
            return;
        }

        var previousStatusText = StatusText.Text;
        _isRefreshingDynamicDropdowns = true;
        try
        {
            StatusText.Text = $"Loading dynamic parameters for {module.Name}...";

            var currentValues = CollectUserParameters(module);
            foreach (var parameter in dynamicDropdownParameters)
            {
                if (!_parameterEditors.TryGetValue(parameter.Name!, out var editor) || editor is not ComboBox comboBox)
                {
                    continue;
                }

                await PopulateDynamicDropdownOptionsAsync(module, parameter, comboBox, currentValues);
                currentValues[parameter.Name!] = comboBox.SelectedItem?.ToString() ?? comboBox.Text;
            }

        }
        finally
        {
            if (_selectedModule == module)
            {
                StatusText.Text = previousStatusText;
            }

            _isRefreshingDynamicDropdowns = false;
        }
    }

    private async Task PopulateDynamicDropdownOptionsAsync(
        ModuleDefinition module,
        ModuleParameterDefinition parameter,
        ComboBox comboBox,
        IReadOnlyDictionary<string, object?> currentValues)
    {
        if (_selectedModule != module)
        {
            return;
        }

        var previousSelection = comboBox.SelectedItem?.ToString() ?? comboBox.Text;
        SetComboLoading(comboBox);
        var options = await Task.Run(() => ResolveDropdownOptions(module, parameter, currentValues));
        if (_selectedModule != module)
        {
            return;
        }

        if (options.Count == 0)
        {
            comboBox.ItemsSource = new[] { DynamicOptionsUnavailableText };
            comboBox.SelectedIndex = 0;
            comboBox.IsEnabled = false;
            return;
        }

        comboBox.ItemsSource = options;
        comboBox.IsEnabled = true;

        if (TrySelectOption(comboBox, options, previousSelection))
        {
            return;
        }

        var defaultText = ConvertDefaultNodeToString(parameter.DefaultValue);
        if (TrySelectOption(comboBox, options, defaultText))
        {
            return;
        }

        comboBox.SelectedIndex = 0;
    }

    private static void SetComboLoading(ComboBox comboBox)
    {
        comboBox.ItemsSource = new[] { DynamicOptionsLoadingText };
        comboBox.SelectedIndex = 0;
        comboBox.IsEnabled = false;
    }

    private static bool TrySelectOption(ComboBox comboBox, IReadOnlyList<string> options, string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate) || !options.Contains(candidate, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        comboBox.SelectedItem = options.First(option => option.Equals(candidate, StringComparison.OrdinalIgnoreCase));
        return true;
    }

    private static IReadOnlyList<string> ResolveDriveOptions(ModuleParameterDefinition parameter)
    {
        var options = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var option in parameter.Options ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(option))
            {
                continue;
            }

            var normalized = NormalizeDriveValue(option) ?? option.Trim();
            options.Add(normalized);
        }

        foreach (var drive in DriveInfo.GetDrives())
        {
            var normalized = NormalizeDriveValue(drive.Name);
            if (!string.IsNullOrWhiteSpace(normalized))
            {
                options.Add(normalized);
            }
        }

        return options
            .OrderBy(option => option, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string? NormalizeDriveValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();

        if (trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
        {
            return $"{char.ToUpperInvariant(trimmed[0])}:";
        }

        if (trimmed.Length == 1 && char.IsLetter(trimmed[0]))
        {
            return $"{char.ToUpperInvariant(trimmed[0])}:";
        }

        return trimmed;
    }

    private IReadOnlyList<string> ResolveDropdownOptions(
        ModuleDefinition module,
        ModuleParameterDefinition parameter,
        IReadOnlyDictionary<string, object?> currentValues)
    {
        var staticOptions = parameter.Options
            .Where(option => !string.IsNullOrWhiteSpace(option))
            .Select(option => option.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (string.IsNullOrWhiteSpace(parameter.PopulateScript))
        {
            return staticOptions;
        }

        var dynamicOptions = TryLoadDynamicDropdownOptions(module, parameter, currentValues);
        return dynamicOptions.Count > 0 ? dynamicOptions : staticOptions;
    }

    private IReadOnlyList<string> TryLoadDynamicDropdownOptions(
        ModuleDefinition module,
        ModuleParameterDefinition parameter,
        IReadOnlyDictionary<string, object?> currentValues)
    {
        if (string.IsNullOrWhiteSpace(parameter.PopulateScript))
        {
            return Array.Empty<string>();
        }

        var populateScriptPath = parameter.PopulateScript;
        var scriptPath = Path.IsPathFullyQualified(populateScriptPath)
            ? populateScriptPath
            : Path.GetFullPath(Path.Combine(module.ModuleDirectory, populateScriptPath));

        if (!File.Exists(scriptPath))
        {
            _diagnostics.Add($"[WARNING] Dynamic options script not found: {scriptPath}");
            return Array.Empty<string>();
        }

        var processStartInfo = new ProcessStartInfo
        {
            FileName = ResolvePopulateShellExecutable(module.Shell),
            WorkingDirectory = Directory.Exists(module.ModuleDirectory)
                ? module.ModuleDirectory
                : Environment.CurrentDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        processStartInfo.ArgumentList.Add("-NoProfile");
        processStartInfo.ArgumentList.Add("-ExecutionPolicy");
        processStartInfo.ArgumentList.Add("Bypass");
        processStartInfo.ArgumentList.Add("-File");
        processStartInfo.ArgumentList.Add(scriptPath);
        foreach (var argName in parameter.PopulateArgs ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(argName))
            {
                continue;
            }

            processStartInfo.ArgumentList.Add($"-{argName}");
            var value = currentValues.TryGetValue(argName, out var providedValue)
                ? providedValue
                : null;
            processStartInfo.ArgumentList.Add(ConvertPopulateArgumentValue(value));
        }

        try
        {
            (IReadOnlyList<string> Options, string ErrorText) ExecuteOnce()
            {
                using var process = new Process { StartInfo = processStartInfo };
                if (!process.Start())
                {
                    _diagnostics.Add($"[WARNING] Failed to start dynamic options script: {scriptPath}");
                    return (Array.Empty<string>(), string.Empty);
                }

                var stdoutTask = process.StandardOutput.ReadToEndAsync();
                var stderrTask = process.StandardError.ReadToEndAsync();

                if (!process.WaitForExit(DynamicOptionsTimeoutMilliseconds))
                {
                    TryTerminateProcess(process);
                    _diagnostics.Add($"[WARNING] Dynamic options script timed out: {scriptPath}");
                    return (Array.Empty<string>(), string.Empty);
                }

                Task.WaitAll(stdoutTask, stderrTask);

                var outputText = stdoutTask.Result ?? string.Empty;
                var errorText = stderrTask.Result ?? string.Empty;
                var options = ParseDynamicOptions(outputText);
                return (options, errorText);
            }

            var result = ExecuteOnce();
            if (result.Options.Count == 0
                && string.IsNullOrWhiteSpace(result.ErrorText)
                && (parameter.PopulateArgs?.Count ?? 0) > 0)
            {
                // Storage state can lag briefly after a parent selection change.
                Task.Delay(250).Wait();
                result = ExecuteOnce();
            }

            if (result.Options.Count == 0 && IsPartitionPopulateParameter(parameter))
            {
                var fallbackOptions = TryLoadPartitionFallbackOptions(module, currentValues);
                if (fallbackOptions.Count > 0)
                {
                    return fallbackOptions;
                }
            }

            if (result.Options.Count == 0 && !string.IsNullOrWhiteSpace(result.ErrorText))
            {
                var firstErrorLine = result.ErrorText
                    .Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(firstErrorLine))
                {
                    _diagnostics.Add($"[WARNING] Dynamic options error for {module.Name}/{parameter.Name}: {firstErrorLine}");
                    return [firstErrorLine];
                }
            }

            return result.Options;
        }
        catch (Exception ex)
        {
            _diagnostics.Add($"[WARNING] Dynamic options failed for {module.Name}/{parameter.Name}: {ex.Message}");
            return Array.Empty<string>();
        }
    }

    private static IReadOnlyList<string> ParseDynamicOptions(string outputText)
    {
        if (string.IsNullOrWhiteSpace(outputText))
        {
            return Array.Empty<string>();
        }

        return outputText
            .Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string ConvertPopulateArgumentValue(object? value)
    {
        return value switch
        {
            null => string.Empty,
            bool booleanValue => booleanValue ? "true" : "false",
            DateTime dateTimeValue => dateTimeValue.ToString("o", CultureInfo.InvariantCulture),
            DateTimeOffset dateTimeOffsetValue => dateTimeOffsetValue.ToString("o", CultureInfo.InvariantCulture),
            IFormattable formattableValue => formattableValue.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty
        };
    }

    private static bool IsPartitionPopulateParameter(ModuleParameterDefinition parameter)
    {
        if (!string.IsNullOrWhiteSpace(parameter.Name)
            && parameter.Name.Equals("PartitionNumber", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(parameter.PopulateScript)
            && parameter.PopulateScript.Contains("populate_partitions", StringComparison.OrdinalIgnoreCase);
    }

    private IReadOnlyList<string> TryLoadPartitionFallbackOptions(
        ModuleDefinition module,
        IReadOnlyDictionary<string, object?> currentValues)
    {
        if (!currentValues.TryGetValue("DiskNumber", out var diskValue))
        {
            return Array.Empty<string>();
        }

        var diskText = diskValue?.ToString() ?? string.Empty;
        var match = Regex.Match(diskText, @"^\s*(?<disk>\d+)");
        if (!match.Success)
        {
            return Array.Empty<string>();
        }

        var diskNumber = match.Groups["disk"].Value;
        var command = string.Join(
            Environment.NewLine,
            [
                "$diskNumber = " + diskNumber,
                "Get-Partition -DiskNumber $diskNumber -ErrorAction SilentlyContinue |",
                "Sort-Object PartitionNumber |",
                "ForEach-Object {",
                "    $drive = if ($_.DriveLetter) { ($_.DriveLetter + ':') } else { '(No letter)' }",
                "    $sizeGb = [math]::Round($_.Size / 1GB, 2)",
                "    $type = if ($_.Type) { $_.Type } else { 'Unknown' }",
                "    Write-Output ($_.PartitionNumber.ToString() + '  |  ' + $drive + ' (' + $sizeGb + ' GB) - ' + $type)",
                "}"
            ]);

        var processStartInfo = new ProcessStartInfo
        {
            FileName = ResolvePopulateShellExecutable(module.Shell),
            WorkingDirectory = Directory.Exists(module.ModuleDirectory)
                ? module.ModuleDirectory
                : Environment.CurrentDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        processStartInfo.ArgumentList.Add("-NoProfile");
        processStartInfo.ArgumentList.Add("-ExecutionPolicy");
        processStartInfo.ArgumentList.Add("Bypass");
        processStartInfo.ArgumentList.Add("-Command");
        processStartInfo.ArgumentList.Add(command);

        try
        {
            using var process = new Process { StartInfo = processStartInfo };
            if (!process.Start())
            {
                return Array.Empty<string>();
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit(DynamicOptionsTimeoutMilliseconds))
            {
                TryTerminateProcess(process);
                return Array.Empty<string>();
            }

            Task.WaitAll(stdoutTask, stderrTask);
            var options = ParseDynamicOptions(stdoutTask.Result ?? string.Empty);
            return options;
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static string ResolvePopulateShellExecutable(string shell)
    {
        var normalizedShell = NormalizeShellName(shell);

        foreach (var candidate in GetPopulateShellCandidates(normalizedShell))
        {
            if (TryResolveExecutablePath(candidate, out var resolvedPath))
            {
                return resolvedPath;
            }
        }

        return normalizedShell switch
        {
            "powershell" => "powershell.exe",
            "pwsh" => "pwsh.exe",
            _ => shell.Trim()
        };
    }

    private static string NormalizeShellName(string shell)
    {
        if (string.IsNullOrWhiteSpace(shell))
        {
            return "pwsh";
        }

        var lowered = shell.Trim().ToLowerInvariant();
        var compact = new string(lowered.Where(char.IsLetterOrDigit).ToArray());
        return compact switch
        {
            "windowspowershell" => "powershell",
            "windowspowershellv10" => "powershell",
            "powershell" => "powershell",
            "powershellexe" => "powershell",
            "pwsh" => "pwsh",
            "pwshexe" => "pwsh",
            _ => lowered
        };
    }

    private static IEnumerable<string> GetPopulateShellCandidates(string normalizedShell)
    {
        var windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var defaultWindowsPowerShell = Path.Combine(windowsDirectory, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");

        if (normalizedShell == "pwsh")
        {
            yield return "powershell.exe";
            yield return "powershell";
            yield return defaultWindowsPowerShell;
            yield return "pwsh.exe";
            yield return "pwsh";
            yield break;
        }

        if (normalizedShell == "powershell")
        {
            yield return "powershell.exe";
            yield return "powershell";
            yield return defaultWindowsPowerShell;
            yield return "pwsh.exe";
            yield return "pwsh";
            yield break;
        }

        yield return normalizedShell;
    }

    private static bool TryResolveExecutablePath(string candidate, out string resolvedPath)
    {
        resolvedPath = string.Empty;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        if (Path.IsPathFullyQualified(candidate))
        {
            if (File.Exists(candidate))
            {
                resolvedPath = candidate;
                return true;
            }

            return false;
        }

        var hasExtension = Path.HasExtension(candidate);
        var pathEntries = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var pathEntry in pathEntries)
        {
            if (string.IsNullOrWhiteSpace(pathEntry))
            {
                continue;
            }

            var directPath = Path.Combine(pathEntry, candidate);
            if (File.Exists(directPath))
            {
                resolvedPath = directPath;
                return true;
            }

            if (hasExtension)
            {
                continue;
            }

            var exePath = directPath + ".exe";
            if (File.Exists(exePath))
            {
                resolvedPath = exePath;
                return true;
            }
        }

        return false;
    }

    private static void TryTerminateProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // best effort
        }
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
                ToggleButton toggleButton => toggleButton.IsChecked ?? false,
                ComboBox comboBox when comboBox.IsEnabled => comboBox.SelectedItem?.ToString() ?? comboBox.Text,
                ComboBox => string.Empty,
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
        lines.AddRange(_executionOutput.Select(line => line.Text));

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
        var line = $"[{DateTimeOffset.Now:HH:mm:ss}] {message}";
        _executionOutput.Add(new ExecutionOutputEntry(line, ResolveOutputBrush(line, isError: false)));
        ExecutionOutputListBox.ScrollIntoView(_executionOutput.LastOrDefault());
    }

    private void AppendProcessOutput(string message, bool isError, DateTimeOffset timestamp)
    {
        var line = isError
            ? $"[{timestamp:HH:mm:ss}] ERR {message}"
            : $"[{timestamp:HH:mm:ss}] {message}";
        _executionOutput.Add(new ExecutionOutputEntry(line, ResolveOutputBrush(line, isError)));
        ExecutionOutputListBox.ScrollIntoView(_executionOutput.LastOrDefault());
    }

    private static Brush ResolveOutputBrush(string line, bool isError)
    {
        if (isError
            || line.Contains(" ERR ", StringComparison.OrdinalIgnoreCase)
            || line.Contains("[ERROR]", StringComparison.OrdinalIgnoreCase)
            || line.Contains("Execution failed", StringComparison.OrdinalIgnoreCase))
        {
            return OutputErrorBrush;
        }

        if (line.Contains("[WARNING]", StringComparison.OrdinalIgnoreCase)
            || line.Contains("timed out", StringComparison.OrdinalIgnoreCase)
            || line.Contains("canceled", StringComparison.OrdinalIgnoreCase))
        {
            return OutputWarningBrush;
        }

        if (line.Contains("[OK]", StringComparison.OrdinalIgnoreCase)
            || line.Contains("exit code 0", StringComparison.OrdinalIgnoreCase)
            || line.Contains("completed successfully", StringComparison.OrdinalIgnoreCase))
        {
            return OutputSuccessBrush;
        }

        if (line.Contains("WHATIF", StringComparison.OrdinalIgnoreCase))
        {
            return OutputWhatIfBrush;
        }

        if (line.Contains("Starting module", StringComparison.OrdinalIgnoreCase)
            || line.Contains("Script:", StringComparison.OrdinalIgnoreCase)
            || line.Contains("Timeout:", StringComparison.OrdinalIgnoreCase)
            || line.Contains("Saved log:", StringComparison.OrdinalIgnoreCase))
        {
            return OutputInfoBrush;
        }

        if (line.Contains("[Status]", StringComparison.OrdinalIgnoreCase))
        {
            return OutputStatusBrush;
        }

        return OutputDefaultBrush;
    }

    private void SetProgressIdle()
    {
        _hasProgressUpdates = false;
        ExecutionProgressBar.IsIndeterminate = false;
        ExecutionProgressBar.Value = 0;
        ExecutionProgressText.Text = "Idle";
    }

    private void PrepareProgressForRun()
    {
        _hasProgressUpdates = false;
        ExecutionProgressBar.IsIndeterminate = true;
        ExecutionProgressBar.Value = 0;
        ExecutionProgressText.Text = "Running...";
    }

    private bool TryHandleProgressLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        var markerMatch = ProgressMarkerRegex.Match(line);
        if (!markerMatch.Success)
        {
            return false;
        }

        var markerIndex = line.IndexOf(ProgressMarkerToken, StringComparison.OrdinalIgnoreCase);
        if (markerIndex < 0)
        {
            // Marker matched with extra whitespace formatting; still suppress from output.
            return true;
        }

        var payload = line[(markerIndex + ProgressMarkerToken.Length)..];
        var valueMatch = LeadingProgressValueRegex.Match(payload);
        if (!valueMatch.Success)
        {
            return true;
        }

        if (!int.TryParse(valueMatch.Groups["value"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var percent))
        {
            return true;
        }

        percent = Math.Clamp(percent, 0, 100);
        _hasProgressUpdates = true;
        ExecutionProgressBar.IsIndeterminate = false;
        ExecutionProgressBar.Value = percent;
        ExecutionProgressText.Text = $"{percent}%";
        return true;
    }

    private void FinalizeProgress(ModuleExecutionResult result)
    {
        ExecutionProgressBar.IsIndeterminate = false;

        if (result.TimedOut)
        {
            ExecutionProgressText.Text = "Timed out";
            return;
        }

        if (result.WasCanceled)
        {
            ExecutionProgressText.Text = "Canceled";
            return;
        }

        if (_hasProgressUpdates)
        {
            ExecutionProgressBar.Value = 100;
            ExecutionProgressText.Text = "100%";
            return;
        }

        ExecutionProgressBar.Value = 100;
        ExecutionProgressText.Text = "Done";
    }

    private void CopyOutputToClipboard(bool selectedOnly)
    {
        var lines = selectedOnly
            ? ExecutionOutputListBox.SelectedItems
                .Cast<object>()
                .Select(item => item is ExecutionOutputEntry entry ? entry.Text : item?.ToString() ?? string.Empty)
                .ToArray()
            : _executionOutput.Select(line => line.Text).ToArray();

        if (lines.Length == 0)
        {
            StatusText.Text = "No execution output to copy.";
            return;
        }

        var text = string.Join(Environment.NewLine, lines);
        Clipboard.SetText(text);
        StatusText.Text = selectedOnly
            ? $"Copied {lines.Length} selected output line(s)."
            : $"Copied {lines.Length} output line(s).";
    }

    private void SetExecutionUiState(bool isRunning)
    {
        RunButton.IsEnabled = !isRunning;
        StopButton.IsEnabled = isRunning;
        RefreshButton.IsEnabled = !isRunning;
        ClearOutputButton.IsEnabled = !isRunning;
        ModuleTreeView.IsEnabled = !isRunning;
        ManagerBrowseButton.IsEnabled = !isRunning;
        ManagerRefreshButton.IsEnabled = !isRunning;
        ManagerTreeView.IsEnabled = !isRunning;
        ManagerMoveUpButton.IsEnabled = !isRunning;
        ManagerMoveDownButton.IsEnabled = !isRunning;
        ManagerMoveToCategoryButton.IsEnabled = !isRunning;
        ManagerAddCategoryButton.IsEnabled = !isRunning;
        ManagerAddModuleButton.IsEnabled = !isRunning;
        ManagerDeleteButton.IsEnabled = !isRunning;
        ManagerRestoreButton.IsEnabled = !isRunning;
        ManagerApplyButton.IsEnabled = !isRunning;
        ManagerSaveCategoriesButton.IsEnabled = !isRunning;
        ManagerSaveAllButton.IsEnabled = !isRunning;
        ManagerCancelButton.IsEnabled = !isRunning;
    }

    private void ResetSelectionUI()
    {
        _selectedModule = null;
        SelectedModuleHeaderText.Text = "Select a module to preview its description.";
        ParametersPanel.Children.Clear();
        _parameterEditors.Clear();
        ScrollParametersToTop();
    }

    private void ScrollParametersToTop()
    {
        ParametersScrollViewer.ScrollToVerticalOffset(0);
    }

    private string? ResolveModulesRoot()
    {
        if (!string.IsNullOrWhiteSpace(_modulesRootOverride) && Directory.Exists(_modulesRootOverride))
        {
            return Path.GetFullPath(_modulesRootOverride);
        }

        // Portable mode: prefer modules folder next to the running executable.
        var baseDirectory = AppContext.BaseDirectory;
        var localModules = Path.GetFullPath(Path.Combine(baseDirectory, "modules"));
        if (Directory.Exists(localModules))
        {
            return localModules;
        }

        // Fallback for layouts where exe is inside a subfolder (e.g., dist\win-x64).
        var parentModules = Path.GetFullPath(Path.Combine(baseDirectory, "..", "modules"));
        if (Directory.Exists(parentModules))
        {
            return parentModules;
        }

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

        var repoModules = Path.GetFullPath(Path.Combine(repoRoot.FullName, "modules"));
        if (Directory.Exists(repoModules))
        {
            return repoModules;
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

    public sealed class CategoryItem
    {
        public CategoryItem(string name, int order)
        {
            Name = name;
            Order = order;
        }

        public string Name { get; }

        public int Order { get; }

        public bool IsExpanded { get; set; }

        public ObservableCollection<ModuleTreeItem> Modules { get; } = [];

        public string Display => $"{Name} ({Modules.Count})";
    }

    public sealed class ModuleTreeItem
    {
        public ModuleTreeItem(ModuleDefinition module)
        {
            Module = module;
        }

        public ModuleDefinition Module { get; }

        public string Display => Module.Name;
    }

    private sealed class ExecutionOutputEntry
    {
        public ExecutionOutputEntry(string text, Brush foreground)
        {
            Text = text;
            Foreground = foreground;
        }

        public string Text { get; }

        public Brush Foreground { get; }

        public override string ToString() => Text;
    }
}
