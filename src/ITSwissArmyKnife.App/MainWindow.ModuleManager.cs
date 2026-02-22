using ITSwissArmyKnife.Core.Modules;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ITSwissArmyKnife.App;

public partial class MainWindow
{
    private void ManagerBrowseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_executionCancellation is not null)
        {
            ManagerStatusText.Text = "Cannot change modules path while a module is running.";
            return;
        }

        var selected = ShowFolderPicker(_currentModulesRoot);
        if (string.IsNullOrWhiteSpace(selected))
        {
            return;
        }

        _modulesRootOverride = selected;
        LoadModules();
    }

    private void ManagerRefreshButton_Click(object sender, RoutedEventArgs e)
    {
        if (_executionCancellation is not null)
        {
            ManagerStatusText.Text = "Cannot refresh while a module is running.";
            return;
        }

        if (_managerHasChanges)
        {
            var result = MessageBox.Show(
                "You have unsaved Module Manager changes. Refresh anyway?",
                "Confirm Refresh",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (result != MessageBoxResult.Yes)
            {
                return;
            }
        }

        LoadModules();
    }

    private void ManagerTreeView_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        _managerSelectedItem = (e.NewValue as TreeViewItem)?.Tag;
        RenderManagerDetails();
    }

    private void ManagerMoveUpButton_Click(object sender, RoutedEventArgs e)
    {
        switch (_managerSelectedItem)
        {
            case ManagerCategoryRecord category when !category.IsDeleted:
                MoveManagerCategory(category, -1);
                break;
            case ManagerModuleRecord module when !module.IsDeleted:
                MoveManagerModule(module, -1);
                break;
            default:
                ManagerStatusText.Text = "Select an active category or module first.";
                break;
        }
    }

    private void ManagerMoveDownButton_Click(object sender, RoutedEventArgs e)
    {
        switch (_managerSelectedItem)
        {
            case ManagerCategoryRecord category when !category.IsDeleted:
                MoveManagerCategory(category, +1);
                break;
            case ManagerModuleRecord module when !module.IsDeleted:
                MoveManagerModule(module, +1);
                break;
            default:
                ManagerStatusText.Text = "Select an active category or module first.";
                break;
        }
    }

    private void ManagerMoveToCategoryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_managerSelectedItem is not ManagerModuleRecord module || module.IsDeleted)
        {
            ManagerStatusText.Text = "Select an active module first.";
            return;
        }

        var sourceCategory = FindManagerCategoryForModule(module);
        if (sourceCategory is null)
        {
            ManagerStatusText.Text = "Unable to resolve source category.";
            return;
        }

        var categoryNames = GetActiveManagerCategories().Select(category => category.Name).ToArray();
        if (categoryNames.Length == 0)
        {
            ManagerStatusText.Text = "No categories available.";
            return;
        }

        var selectedCategoryName = ShowCategoryPickerDialog(
            "Move Module",
            $"Move '{module.Name}' to:",
            categoryNames,
            sourceCategory.Name);
        if (string.IsNullOrWhiteSpace(selectedCategoryName)
            || selectedCategoryName.Equals(sourceCategory.Name, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var targetCategory = _managerCategories.FirstOrDefault(category =>
            !category.IsDeleted && category.Name.Equals(selectedCategoryName, StringComparison.OrdinalIgnoreCase));
        if (targetCategory is null)
        {
            ManagerStatusText.Text = "Target category not found.";
            return;
        }

        sourceCategory.Modules.Remove(module);
        targetCategory.Modules.Add(module);
        module.Category = targetCategory.Name;

        NormalizeManagerModuleOrders(sourceCategory);
        NormalizeManagerModuleOrders(targetCategory);
        MarkManagerChanged($"Moved module '{module.Name}' to '{targetCategory.Name}'.");
        RebuildManagerTree(module);
    }

    private void ManagerAddCategoryButton_Click(object sender, RoutedEventArgs e)
    {
        var categoryName = ShowTextInputDialog("Add Category", "Category name:");
        if (string.IsNullOrWhiteSpace(categoryName))
        {
            return;
        }

        categoryName = categoryName.Trim();
        if (_managerCategories.Any(category =>
                !category.IsDeleted && category.Name.Equals(categoryName, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show(
                $"Category '{categoryName}' already exists.",
                "Duplicate Category",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var category = new ManagerCategoryRecord(categoryName, GetNextCategoryOrder(), categoryName, isNew: true, isDeleted: false);
        _managerCategories.Add(category);
        NormalizeManagerCategoryOrders();
        MarkManagerChanged($"Added category '{categoryName}'.");
        RebuildManagerTree(category);
    }

    private void ManagerAddModuleButton_Click(object sender, RoutedEventArgs e)
    {
        var activeCategories = GetActiveManagerCategories().ToArray();
        if (activeCategories.Length == 0)
        {
            ManagerStatusText.Text = "Add a category first.";
            return;
        }

        var selectedFolder = ShowFolderPicker(_currentModulesRoot);
        if (string.IsNullOrWhiteSpace(selectedFolder))
        {
            return;
        }

        var runScriptPath = Path.Combine(selectedFolder, "run.ps1");
        if (!File.Exists(runScriptPath))
        {
            MessageBox.Show(
                "The selected folder must contain run.ps1.",
                "Invalid Module Folder",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var selectedCategory = ShowCategoryPickerDialog(
            "Add Module",
            "Select target category:",
            activeCategories.Select(category => category.Name).ToArray(),
            activeCategories[0].Name);
        if (string.IsNullOrWhiteSpace(selectedCategory))
        {
            return;
        }

        var targetCategory = activeCategories.First(category =>
            category.Name.Equals(selectedCategory, StringComparison.OrdinalIgnoreCase));
        var manifestPath = Path.Combine(selectedFolder, "module.json");
        var manifest = TryReadManifestJson(manifestPath) ?? new JsonObject();

        var folderName = Path.GetFileName(selectedFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var moduleName = GetJsonString(manifest, "name")
            ?? GetJsonString(manifest, "Name")
            ?? folderName;
        var moduleId = GetJsonString(manifest, "id")
            ?? GetJsonString(manifest, "Id")
            ?? SlugifyModuleName(moduleName);
        var description = GetJsonString(manifest, "description")
            ?? GetJsonString(manifest, "Description")
            ?? string.Empty;
        var shell = GetJsonString(manifest, "shell")
            ?? GetJsonString(manifest, "Shell")
            ?? "Pwsh";
        var runPath = GetJsonString(manifest, "runPath")
            ?? GetJsonString(manifest, "RunPath")
            ?? "run.ps1";
        var requiresAdmin = GetJsonBool(manifest, "requiresAdmin")
            ?? GetJsonBool(manifest, "RequiresAdmin")
            ?? false;

        var module = new ManagerModuleRecord(
            moduleId,
            moduleName,
            targetCategory.Name,
            targetCategory.Modules.Count(mod => !mod.IsDeleted) + 1,
            description,
            requiresAdmin,
            shell,
            runPath,
            manifestPath,
            selectedFolder,
            folderName,
            manifest,
            selectedFolder,
            isNew: true,
            isDeleted: false);

        targetCategory.Modules.Add(module);
        NormalizeManagerModuleOrders(targetCategory);
        MarkManagerChanged($"Added module '{module.Name}'.");
        RebuildManagerTree(module);
    }

    private void ManagerDeleteButton_Click(object sender, RoutedEventArgs e)
    {
        switch (_managerSelectedItem)
        {
            case ManagerCategoryRecord category:
            {
                if (category.Modules.Any(module => !module.IsDeleted))
                {
                    MessageBox.Show(
                        "Cannot delete a category that still contains modules.",
                        "Delete Category",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                    return;
                }

                category.IsDeleted = true;
                MarkManagerChanged($"Category '{category.Name}' marked for deletion.");
                RebuildManagerTree(category);
                break;
            }
            case ManagerModuleRecord module:
            {
                module.IsDeleted = true;
                var category = FindManagerCategoryForModule(module);
                if (category is not null)
                {
                    NormalizeManagerModuleOrders(category);
                }

                MarkManagerChanged($"Module '{module.Name}' marked for deletion.");
                RebuildManagerTree(module);
                break;
            }
            default:
                ManagerStatusText.Text = "Select a category or module to delete.";
                break;
        }
    }

    private void ManagerRestoreButton_Click(object sender, RoutedEventArgs e)
    {
        switch (_managerSelectedItem)
        {
            case ManagerCategoryRecord category when category.IsDeleted:
                category.IsDeleted = false;
                MarkManagerChanged($"Category '{category.Name}' restored.");
                RebuildManagerTree(category);
                break;
            case ManagerModuleRecord module when module.IsDeleted:
                module.IsDeleted = false;
                MarkManagerChanged($"Module '{module.Name}' restored.");
                RebuildManagerTree(module);
                break;
            default:
                ManagerStatusText.Text = "Select a deleted category/module to restore.";
                break;
        }
    }

    private void ManagerApplyButton_Click(object sender, RoutedEventArgs e)
    {
        switch (_managerSelectedItem)
        {
            case ManagerCategoryRecord category:
                ApplyManagerCategoryChanges(category);
                break;
            case ManagerModuleRecord module:
                ApplyManagerModuleChanges(module);
                break;
            default:
                ManagerStatusText.Text = "Select a category or module first.";
                break;
        }
    }

    private void ManagerSaveCategoriesButton_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureManagerModulesRoot())
        {
            return;
        }

        try
        {
            PersistCategoriesJson();
            EnsureCategoryFolders();
            ManagerStatusText.Text = "Saved categories.json.";
        }
        catch (Exception ex)
        {
            ManagerStatusText.Text = $"Failed to save categories: {ex.Message}";
        }
    }

    private void ManagerSaveAllButton_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureManagerModulesRoot())
        {
            return;
        }

        try
        {
            PersistCategoriesJson();
            EnsureCategoryFolders();
            PersistModulesToDisk();

            _managerHasChanges = false;
            ManagerStatusText.Text = "Saved all module manager changes.";
            LoadModules();
        }
        catch (Exception ex)
        {
            ManagerStatusText.Text = $"Save failed: {ex.Message}";
        }
    }

    private void ManagerCancelButton_Click(object sender, RoutedEventArgs e)
    {
        if (_managerHasChanges)
        {
            var result = MessageBox.Show(
                "Discard unsaved Module Manager changes?",
                "Discard Changes",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (result != MessageBoxResult.Yes)
            {
                return;
            }
        }

        LoadModules();
    }

    private void InitializeManagerWorkspace(string modulesRoot, IReadOnlyList<ModuleDefinition> modules)
    {
        _managerCategories.Clear();

        foreach (var (name, order) in ReadCategoryOrderConfiguration(modulesRoot))
        {
            _managerCategories.Add(new ManagerCategoryRecord(name, order, name, isNew: false, isDeleted: false));
        }

        foreach (var module in modules.OrderBy(mod => mod.CategoryOrder).ThenBy(mod => mod.Category).ThenBy(mod => mod.Order))
        {
            var category = _managerCategories.FirstOrDefault(existing =>
                existing.Name.Equals(module.Category, StringComparison.OrdinalIgnoreCase));
            if (category is null)
            {
                category = new ManagerCategoryRecord(module.Category, module.CategoryOrder, module.Category, isNew: false, isDeleted: false);
                _managerCategories.Add(category);
            }

            var folderName = Path.GetFileName(module.ModuleDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var managerModule = new ManagerModuleRecord(
                module.Id,
                module.Name,
                module.Category,
                module.Order,
                module.Description,
                module.RequiresAdmin,
                module.Shell,
                module.RunPath,
                module.ManifestPath,
                module.ModuleDirectory,
                folderName,
                TryReadManifestJson(module.ManifestPath) ?? new JsonObject(),
                sourceDirectory: null,
                isNew: false,
                isDeleted: false);

            category.Modules.Add(managerModule);
        }

        NormalizeManagerCategoryOrders();
        foreach (var category in _managerCategories)
        {
            NormalizeManagerModuleOrders(category);
        }

        _managerSelectedItem = null;
        _managerHasChanges = false;
        RebuildManagerTree();
    }

    private void ClearManagerWorkspace()
    {
        _managerCategories.Clear();
        _managerSelectedItem = null;
        _managerHasChanges = false;
        ManagerTreeView.Items.Clear();

        ManagerDetailsPanel.Children.Clear();
        ManagerDetailsPanel.Children.Add(new TextBlock
        {
            Text = "Nothing selected.",
            Foreground = Brushes.DimGray,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 24, 0, 0)
        });

        _managerNameEditor = null;
        _managerOrderEditor = null;
        _managerCategoryEditor = null;
        _managerDescriptionEditor = null;
    }

    private IReadOnlyList<(string Name, int Order)> ReadCategoryOrderConfiguration(string modulesRoot)
    {
        var path = Path.Combine(modulesRoot, "categories.json");
        if (!File.Exists(path))
        {
            return Array.Empty<(string Name, int Order)>();
        }

        try
        {
            var json = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            var categories = json?["Categories"] as JsonArray;
            if (categories is null)
            {
                return Array.Empty<(string Name, int Order)>();
            }

            var result = new List<(string Name, int Order)>();
            foreach (var item in categories.OfType<JsonObject>())
            {
                var name = GetJsonString(item, "Name") ?? GetJsonString(item, "name");
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                var order = GetJsonInt(item, "CategoryOrder")
                    ?? GetJsonInt(item, "categoryOrder")
                    ?? result.Count + 1;
                result.Add((name.Trim(), order));
            }

            return result
                .OrderBy(item => item.Order)
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch
        {
            return Array.Empty<(string Name, int Order)>();
        }
    }

    private void RebuildManagerTree(object? itemToSelect = null)
    {
        ManagerTreeView.Items.Clear();

        foreach (var category in GetActiveManagerCategories())
        {
            var categoryNode = new TreeViewItem
            {
                Header = $"{category.Order:D2}  {category.Name} ({category.Modules.Count(module => !module.IsDeleted)})",
                Tag = category,
                IsExpanded = true
            };

            foreach (var module in category.Modules
                .Where(module => !module.IsDeleted)
                .OrderBy(module => module.Order)
                .ThenBy(module => module.Name, StringComparer.OrdinalIgnoreCase))
            {
                categoryNode.Items.Add(new TreeViewItem
                {
                    Header = $"{module.Order:D2}  {module.Name}",
                    Tag = module
                });
            }

            ManagerTreeView.Items.Add(categoryNode);
        }

        var deletedCategories = _managerCategories.Where(category => category.IsDeleted).ToArray();
        var deletedModules = _managerCategories
            .SelectMany(category => category.Modules.Where(module => module.IsDeleted))
            .ToArray();
        if (deletedCategories.Length > 0 || deletedModules.Length > 0)
        {
            var deletedRoot = new TreeViewItem
            {
                Header = "Deleted Items",
                IsExpanded = true
            };

            foreach (var category in deletedCategories.OrderBy(category => category.Name, StringComparer.OrdinalIgnoreCase))
            {
                deletedRoot.Items.Add(new TreeViewItem
                {
                    Header = $"[Category] {category.Name}",
                    Tag = category
                });
            }

            foreach (var module in deletedModules.OrderBy(module => module.Name, StringComparer.OrdinalIgnoreCase))
            {
                deletedRoot.Items.Add(new TreeViewItem
                {
                    Header = $"[Module] {module.Name}",
                    Tag = module
                });
            }

            ManagerTreeView.Items.Add(deletedRoot);
        }

        if (itemToSelect is not null)
        {
            TrySelectManagerTreeItem(itemToSelect);
        }

        RenderManagerDetails();
    }

    private bool TrySelectManagerTreeItem(object target)
    {
        foreach (var item in ManagerTreeView.Items.OfType<TreeViewItem>())
        {
            if (TrySelectManagerTreeItemRecursive(item, target))
            {
                item.BringIntoView();
                return true;
            }
        }

        return false;
    }

    private static bool TrySelectManagerTreeItemRecursive(TreeViewItem item, object target)
    {
        if (ReferenceEquals(item.Tag, target))
        {
            item.IsSelected = true;
            return true;
        }

        foreach (var child in item.Items.OfType<TreeViewItem>())
        {
            if (TrySelectManagerTreeItemRecursive(child, target))
            {
                item.IsExpanded = true;
                return true;
            }
        }

        return false;
    }

    private IEnumerable<ManagerCategoryRecord> GetActiveManagerCategories()
    {
        return _managerCategories
            .Where(category => !category.IsDeleted)
            .OrderBy(category => category.Order)
            .ThenBy(category => category.Name, StringComparer.OrdinalIgnoreCase);
    }

    private void NormalizeManagerCategoryOrders()
    {
        var ordered = GetActiveManagerCategories().ToArray();
        for (var index = 0; index < ordered.Length; index++)
        {
            ordered[index].Order = index + 1;
        }
    }

    private static void NormalizeManagerModuleOrders(ManagerCategoryRecord category)
    {
        var ordered = category.Modules
            .Where(module => !module.IsDeleted)
            .OrderBy(module => module.Order)
            .ThenBy(module => module.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        for (var index = 0; index < ordered.Length; index++)
        {
            ordered[index].Order = index + 1;
        }
    }

    private void MoveManagerCategory(ManagerCategoryRecord category, int direction)
    {
        var ordered = GetActiveManagerCategories().ToList();
        var currentIndex = ordered.IndexOf(category);
        var targetIndex = currentIndex + direction;
        if (currentIndex < 0 || targetIndex < 0 || targetIndex >= ordered.Count)
        {
            return;
        }

        (ordered[currentIndex].Order, ordered[targetIndex].Order) = (ordered[targetIndex].Order, ordered[currentIndex].Order);
        NormalizeManagerCategoryOrders();
        MarkManagerChanged($"Moved category '{category.Name}'.");
        RebuildManagerTree(category);
    }

    private void MoveManagerModule(ManagerModuleRecord module, int direction)
    {
        var category = FindManagerCategoryForModule(module);
        if (category is null)
        {
            return;
        }

        var ordered = category.Modules
            .Where(item => !item.IsDeleted)
            .OrderBy(item => item.Order)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var currentIndex = ordered.IndexOf(module);
        var targetIndex = currentIndex + direction;
        if (currentIndex < 0 || targetIndex < 0 || targetIndex >= ordered.Count)
        {
            return;
        }

        (ordered[currentIndex].Order, ordered[targetIndex].Order) = (ordered[targetIndex].Order, ordered[currentIndex].Order);
        NormalizeManagerModuleOrders(category);
        MarkManagerChanged($"Moved module '{module.Name}'.");
        RebuildManagerTree(module);
    }

    private ManagerCategoryRecord? FindManagerCategoryForModule(ManagerModuleRecord module)
    {
        return _managerCategories.FirstOrDefault(category => category.Modules.Contains(module));
    }

    private void RenderManagerDetails()
    {
        ManagerDetailsPanel.Children.Clear();
        _managerNameEditor = null;
        _managerOrderEditor = null;
        _managerCategoryEditor = null;
        _managerDescriptionEditor = null;

        switch (_managerSelectedItem)
        {
            case ManagerCategoryRecord category:
                RenderManagerCategoryDetails(category);
                break;
            case ManagerModuleRecord module:
                RenderManagerModuleDetails(module);
                break;
            default:
                ManagerDetailsPanel.Children.Add(new TextBlock
                {
                    Text = "Nothing selected.",
                    Foreground = Brushes.DimGray,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 24, 0, 0)
                });
                break;
        }
    }

    private void RenderManagerCategoryDetails(ManagerCategoryRecord category)
    {
        ManagerDetailsPanel.Children.Add(new TextBlock { Text = "Category Name", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
        _managerNameEditor = new TextBox { Text = category.Name };
        ManagerDetailsPanel.Children.Add(_managerNameEditor);

        ManagerDetailsPanel.Children.Add(new TextBlock { Text = "Display Order", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 4) });
        _managerOrderEditor = new TextBox { Text = category.Order.ToString(CultureInfo.InvariantCulture) };
        ManagerDetailsPanel.Children.Add(_managerOrderEditor);

        ManagerDetailsPanel.Children.Add(new TextBlock
        {
            Text = category.IsDeleted ? "Status: Deleted" : category.IsNew ? "Status: New category" : "Status: Existing category",
            Margin = new Thickness(0, 12, 0, 0),
            Foreground = Brushes.DimGray
        });
    }

    private void RenderManagerModuleDetails(ManagerModuleRecord module)
    {
        ManagerDetailsPanel.Children.Add(new TextBlock { Text = "Module Name", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
        _managerNameEditor = new TextBox { Text = module.Name };
        ManagerDetailsPanel.Children.Add(_managerNameEditor);

        ManagerDetailsPanel.Children.Add(new TextBlock { Text = "Order", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 4) });
        _managerOrderEditor = new TextBox { Text = module.Order.ToString(CultureInfo.InvariantCulture) };
        ManagerDetailsPanel.Children.Add(_managerOrderEditor);

        ManagerDetailsPanel.Children.Add(new TextBlock { Text = "Category", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 4) });
        _managerCategoryEditor = new ComboBox
        {
            ItemsSource = GetActiveManagerCategories().Select(category => category.Name).ToArray(),
            IsEditable = false
        };
        _managerCategoryEditor.SelectedItem = module.Category;
        ManagerDetailsPanel.Children.Add(_managerCategoryEditor);

        ManagerDetailsPanel.Children.Add(new TextBlock { Text = "Description", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 4) });
        _managerDescriptionEditor = new TextBox
        {
            Text = module.Description,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true,
            Height = 92,
            MinHeight = 92,
            VerticalContentAlignment = VerticalAlignment.Top
        };
        ManagerDetailsPanel.Children.Add(_managerDescriptionEditor);

        ManagerDetailsPanel.Children.Add(new TextBlock
        {
            Text = $"Manifest: {module.ManifestPath}",
            Margin = new Thickness(0, 12, 0, 0),
            Foreground = Brushes.DimGray,
            TextWrapping = TextWrapping.Wrap
        });
    }

    private void ApplyManagerCategoryChanges(ManagerCategoryRecord category)
    {
        if (_managerNameEditor is null || _managerOrderEditor is null)
        {
            return;
        }

        var newName = _managerNameEditor.Text.Trim();
        if (string.IsNullOrWhiteSpace(newName))
        {
            MessageBox.Show("Category name cannot be empty.", "Invalid Category", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!int.TryParse(_managerOrderEditor.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var newOrder))
        {
            MessageBox.Show("Category order must be numeric.", "Invalid Category", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (_managerCategories.Any(existing =>
                !ReferenceEquals(existing, category)
                && !existing.IsDeleted
                && existing.Name.Equals(newName, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show(
                $"A category named '{newName}' already exists.",
                "Duplicate Category",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var oldName = category.Name;
        category.Name = newName;
        category.Order = newOrder;

        if (!oldName.Equals(newName, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var module in category.Modules)
            {
                module.Category = newName;
            }
        }

        NormalizeManagerCategoryOrders();
        MarkManagerChanged($"Applied category changes for '{category.Name}'.");
        RebuildManagerTree(category);
    }

    private void ApplyManagerModuleChanges(ManagerModuleRecord module)
    {
        if (_managerNameEditor is null || _managerOrderEditor is null || _managerCategoryEditor is null || _managerDescriptionEditor is null)
        {
            return;
        }

        var newName = _managerNameEditor.Text.Trim();
        if (string.IsNullOrWhiteSpace(newName))
        {
            MessageBox.Show("Module name cannot be empty.", "Invalid Module", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!int.TryParse(_managerOrderEditor.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var newOrder))
        {
            MessageBox.Show("Module order must be numeric.", "Invalid Module", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var targetCategoryName = (_managerCategoryEditor.SelectedItem?.ToString() ?? module.Category).Trim();
        var sourceCategory = FindManagerCategoryForModule(module);
        var targetCategory = _managerCategories.FirstOrDefault(category =>
            !category.IsDeleted && category.Name.Equals(targetCategoryName, StringComparison.OrdinalIgnoreCase));
        if (sourceCategory is null || targetCategory is null)
        {
            MessageBox.Show("Unable to resolve module category.", "Invalid Module", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        module.Name = newName;
        module.Order = newOrder;
        module.Description = _managerDescriptionEditor.Text.Trim();

        if (!sourceCategory.Name.Equals(targetCategory.Name, StringComparison.OrdinalIgnoreCase))
        {
            sourceCategory.Modules.Remove(module);
            targetCategory.Modules.Add(module);
            module.Category = targetCategory.Name;
            NormalizeManagerModuleOrders(sourceCategory);
        }

        NormalizeManagerModuleOrders(targetCategory);
        MarkManagerChanged($"Applied module changes for '{module.Name}'.");
        RebuildManagerTree(module);
    }

    private int GetNextCategoryOrder()
    {
        return GetActiveManagerCategories().Select(category => category.Order).DefaultIfEmpty(0).Max() + 1;
    }

    private bool EnsureManagerModulesRoot()
    {
        if (string.IsNullOrWhiteSpace(_currentModulesRoot))
        {
            ManagerStatusText.Text = "Modules path is not configured.";
            return false;
        }

        if (!Directory.Exists(_currentModulesRoot))
        {
            ManagerStatusText.Text = "Modules path not found.";
            return false;
        }

        return true;
    }

    private void PersistCategoriesJson()
    {
        if (string.IsNullOrWhiteSpace(_currentModulesRoot))
        {
            throw new InvalidOperationException("Modules path is unavailable.");
        }

        NormalizeManagerCategoryOrders();
        var categoriesArray = new JsonArray();
        foreach (var category in GetActiveManagerCategories())
        {
            categoriesArray.Add(new JsonObject
            {
                ["Name"] = category.Name,
                ["CategoryOrder"] = category.Order
            });
        }

        var root = new JsonObject
        {
            ["Categories"] = categoriesArray
        };

        var options = new JsonSerializerOptions { WriteIndented = true };
        File.WriteAllText(Path.Combine(_currentModulesRoot, "categories.json"), root.ToJsonString(options));
    }

    private void EnsureCategoryFolders()
    {
        if (string.IsNullOrWhiteSpace(_currentModulesRoot))
        {
            return;
        }

        foreach (var category in GetActiveManagerCategories())
        {
            Directory.CreateDirectory(Path.Combine(_currentModulesRoot, category.Name));
        }
    }

    private void PersistModulesToDisk()
    {
        if (string.IsNullOrWhiteSpace(_currentModulesRoot))
        {
            return;
        }

        var deletedRoot = Path.Combine(_currentModulesRoot, "_deleted");
        Directory.CreateDirectory(deletedRoot);

        foreach (var category in _managerCategories)
        {
            foreach (var module in category.Modules.Where(module => module.IsDeleted))
            {
                if (Directory.Exists(module.ModuleDirectory))
                {
                    MovePathToDeleted(module.ModuleDirectory, deletedRoot, "module");
                }
            }
        }

        foreach (var deletedCategory in _managerCategories.Where(category => category.IsDeleted))
        {
            var folder = Path.Combine(_currentModulesRoot, deletedCategory.OriginalName);
            if (Directory.Exists(folder))
            {
                MovePathToDeleted(folder, deletedRoot, "category");
            }
        }

        foreach (var category in GetActiveManagerCategories())
        {
            var categoryFolder = Path.Combine(_currentModulesRoot, category.Name);
            Directory.CreateDirectory(categoryFolder);
            NormalizeManagerModuleOrders(category);

            foreach (var module in category.Modules.Where(module => !module.IsDeleted))
            {
                var folderName = string.IsNullOrWhiteSpace(module.FolderName)
                    ? MakeSafeModuleFolderName(module.Name)
                    : module.FolderName;
                var targetFolder = Path.Combine(categoryFolder, folderName);

                if (module.IsNew)
                {
                    if (!string.IsNullOrWhiteSpace(module.SourceDirectory) && Directory.Exists(module.SourceDirectory))
                    {
                        if (!PathsEqual(module.SourceDirectory, targetFolder))
                        {
                            targetFolder = ResolveUniqueDirectory(targetFolder);
                            CopyDirectory(module.SourceDirectory, targetFolder);
                        }
                        else if (!Directory.Exists(targetFolder))
                        {
                            Directory.CreateDirectory(targetFolder);
                        }
                    }
                    else if (!Directory.Exists(targetFolder))
                    {
                        Directory.CreateDirectory(targetFolder);
                    }
                }
                else if (Directory.Exists(module.ModuleDirectory) && !PathsEqual(module.ModuleDirectory, targetFolder))
                {
                    targetFolder = ResolveUniqueDirectory(targetFolder);
                    Directory.Move(module.ModuleDirectory, targetFolder);
                }
                else if (!Directory.Exists(targetFolder))
                {
                    Directory.CreateDirectory(targetFolder);
                }

                module.ModuleDirectory = targetFolder;
                module.ManifestPath = Path.Combine(targetFolder, "module.json");
                module.Category = category.Name;
                module.Order = Math.Max(1, module.Order);
                WriteModuleManifest(module);
            }
        }
    }

    private static void WriteModuleManifest(ManagerModuleRecord module)
    {
        var json = module.ManifestJson.DeepClone() as JsonObject ?? new JsonObject();
        json["id"] = module.Id;
        json["name"] = module.Name;
        json["category"] = module.Category;
        json["order"] = module.Order;
        json["description"] = module.Description;
        json["requiresAdmin"] = module.RequiresAdmin;
        json["shell"] = module.Shell;
        json["runPath"] = string.IsNullOrWhiteSpace(module.RunPath) ? "run.ps1" : module.RunPath;

        var options = new JsonSerializerOptions { WriteIndented = true };
        File.WriteAllText(module.ManifestPath, json.ToJsonString(options));
    }

    private static void MovePathToDeleted(string sourcePath, string deletedRoot, string prefix)
    {
        var baseName = Path.GetFileName(sourcePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        var target = ResolveUniqueDirectory(Path.Combine(deletedRoot, $"{prefix}_{stamp}_{baseName}"));
        Directory.Move(sourcePath, target);
    }

    private static string ResolveUniqueDirectory(string candidatePath)
    {
        if (!Directory.Exists(candidatePath))
        {
            return candidatePath;
        }

        var parent = Path.GetDirectoryName(candidatePath) ?? string.Empty;
        var name = Path.GetFileName(candidatePath);
        var suffix = 1;
        while (true)
        {
            var candidate = Path.Combine(parent, $"{name}_{suffix:D2}");
            if (!Directory.Exists(candidate))
            {
                return candidate;
            }

            suffix++;
        }
    }

    private static bool PathsEqual(string left, string right)
    {
        return string.Equals(
            Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);
    }

    private static void CopyDirectory(string sourceDirectory, string destinationDirectory)
    {
        Directory.CreateDirectory(destinationDirectory);

        foreach (var directory in Directory.GetDirectories(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(sourceDirectory, directory);
            Directory.CreateDirectory(Path.Combine(destinationDirectory, relative));
        }

        foreach (var file in Directory.GetFiles(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(sourceDirectory, file);
            var destinationFile = Path.Combine(destinationDirectory, relative);
            var destinationFolder = Path.GetDirectoryName(destinationFile);
            if (!string.IsNullOrWhiteSpace(destinationFolder))
            {
                Directory.CreateDirectory(destinationFolder);
            }

            File.Copy(file, destinationFile, overwrite: true);
        }
    }

    private static string MakeSafeModuleFolderName(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "module";
        }

        var invalidChars = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(value.Length);
        foreach (var character in value.Trim())
        {
            builder.Append(invalidChars.Contains(character) ? '_' : character);
        }

        return builder.Length == 0 ? "module" : builder.ToString();
    }

    private static string SlugifyModuleName(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "module";
        }

        var slug = new string(value.Trim().ToLowerInvariant().Select(character =>
            char.IsLetterOrDigit(character) ? character : '-').ToArray());
        while (slug.Contains("--", StringComparison.Ordinal))
        {
            slug = slug.Replace("--", "-", StringComparison.Ordinal);
        }

        return slug.Trim('-');
    }

    private static string? GetJsonString(JsonObject json, string propertyName)
    {
        try
        {
            return json[propertyName]?.GetValue<string>();
        }
        catch
        {
            return null;
        }
    }

    private static int? GetJsonInt(JsonObject json, string propertyName)
    {
        try
        {
            return json[propertyName]?.GetValue<int>();
        }
        catch
        {
            return null;
        }
    }

    private static bool? GetJsonBool(JsonObject json, string propertyName)
    {
        try
        {
            return json[propertyName]?.GetValue<bool>();
        }
        catch
        {
            return null;
        }
    }

    private static JsonObject? TryReadManifestJson(string manifestPath)
    {
        if (string.IsNullOrWhiteSpace(manifestPath) || !File.Exists(manifestPath))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(File.ReadAllText(manifestPath)) as JsonObject;
        }
        catch
        {
            return null;
        }
    }

    private void MarkManagerChanged(string message)
    {
        _managerHasChanges = true;
        ManagerStatusText.Text = message;
    }

    private string? ShowTextInputDialog(string title, string label, string? initial = null)
    {
        var dialog = new Window
        {
            Owner = this,
            Title = title,
            Width = 390,
            Height = 180,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brushes.White
        };

        var root = new Grid { Margin = new Thickness(12) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var text = new TextBlock
        {
            Text = label,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 6)
        };
        var input = new TextBox { Text = initial ?? string.Empty };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0)
        };
        var ok = new Button { Content = "OK", MinWidth = 80 };
        var cancel = new Button { Content = "Cancel", MinWidth = 80, Background = Brushes.Gray };

        string? result = null;
        ok.Click += (_, _) =>
        {
            result = input.Text;
            dialog.DialogResult = true;
            dialog.Close();
        };
        cancel.Click += (_, _) =>
        {
            dialog.DialogResult = false;
            dialog.Close();
        };

        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);

        root.Children.Add(text);
        Grid.SetRow(input, 1);
        root.Children.Add(input);
        Grid.SetRow(buttons, 2);
        root.Children.Add(buttons);
        dialog.Content = root;

        _ = dialog.ShowDialog();
        return result;
    }

    private string? ShowCategoryPickerDialog(string title, string label, IReadOnlyList<string> categories, string? selected = null)
    {
        var dialog = new Window
        {
            Owner = this,
            Title = title,
            Width = 420,
            Height = 190,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brushes.White
        };

        var root = new Grid { Margin = new Thickness(12) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var text = new TextBlock
        {
            Text = label,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 6)
        };
        var combo = new ComboBox
        {
            ItemsSource = categories,
            IsEditable = false
        };

        if (!string.IsNullOrWhiteSpace(selected) && categories.Contains(selected, StringComparer.OrdinalIgnoreCase))
        {
            combo.SelectedItem = categories.First(item => item.Equals(selected, StringComparison.OrdinalIgnoreCase));
        }
        else if (categories.Count > 0)
        {
            combo.SelectedIndex = 0;
        }

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0)
        };
        var ok = new Button { Content = "OK", MinWidth = 80 };
        var cancel = new Button { Content = "Cancel", MinWidth = 80, Background = Brushes.Gray };

        string? result = null;
        ok.Click += (_, _) =>
        {
            result = combo.SelectedItem?.ToString();
            dialog.DialogResult = true;
            dialog.Close();
        };
        cancel.Click += (_, _) =>
        {
            dialog.DialogResult = false;
            dialog.Close();
        };

        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);

        root.Children.Add(text);
        Grid.SetRow(combo, 1);
        root.Children.Add(combo);
        Grid.SetRow(buttons, 2);
        root.Children.Add(buttons);

        dialog.Content = root;
        _ = dialog.ShowDialog();
        return result;
    }

    private sealed class ManagerCategoryRecord
    {
        public ManagerCategoryRecord(string name, int order, string originalName, bool isNew, bool isDeleted)
        {
            Name = name;
            Order = order;
            OriginalName = originalName;
            IsNew = isNew;
            IsDeleted = isDeleted;
        }

        public string Name { get; set; }

        public int Order { get; set; }

        public string OriginalName { get; set; }

        public bool IsNew { get; set; }

        public bool IsDeleted { get; set; }

        public List<ManagerModuleRecord> Modules { get; } = [];
    }

    private sealed class ManagerModuleRecord
    {
        public ManagerModuleRecord(
            string id,
            string name,
            string category,
            int order,
            string description,
            bool requiresAdmin,
            string shell,
            string runPath,
            string manifestPath,
            string moduleDirectory,
            string folderName,
            JsonObject manifestJson,
            string? sourceDirectory,
            bool isNew,
            bool isDeleted)
        {
            Id = id;
            Name = name;
            Category = category;
            Order = order;
            Description = description;
            RequiresAdmin = requiresAdmin;
            Shell = shell;
            RunPath = runPath;
            ManifestPath = manifestPath;
            ModuleDirectory = moduleDirectory;
            FolderName = folderName;
            ManifestJson = manifestJson;
            SourceDirectory = sourceDirectory;
            IsNew = isNew;
            IsDeleted = isDeleted;
        }

        public string Id { get; set; }

        public string Name { get; set; }

        public string Category { get; set; }

        public int Order { get; set; }

        public string Description { get; set; }

        public bool RequiresAdmin { get; set; }

        public string Shell { get; set; }

        public string RunPath { get; set; }

        public string ManifestPath { get; set; }

        public string ModuleDirectory { get; set; }

        public string FolderName { get; set; }

        public JsonObject ManifestJson { get; set; }

        public string? SourceDirectory { get; set; }

        public bool IsNew { get; set; }

        public bool IsDeleted { get; set; }
    }
}
