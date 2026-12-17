using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Ellipse = Avalonia.Controls.Shapes.Ellipse;
using IconPath = Avalonia.Controls.Shapes.Path;

namespace GrpcTester;

public partial class MainWindow
{
    // Keep sidebar actions clear of Fluent's overlay scrollbar.
    private const double SidebarActionRightInset = 16;
    private static readonly Geometry OpenProtoIcon = Geometry.Parse("M2 14 V4 H7 L9 6 H16 V8 M2 14 L5 8 H17 L14 14 Z");
    private static readonly Geometry NewWorkspaceIcon = Geometry.Parse("M3 9 H15 M9 3 V15");
    private static readonly Geometry ImportWorkspaceIcon = Geometry.Parse("M3 11 V16 H15 V11 M9 2 V12 M5 8 L9 12 L13 8");
    private static readonly Geometry RefreshWorkspaceIcon = Geometry.Parse("M15 7 A6 6 0 1 0 15 11 M15 3 V7 H11");
    private static readonly Geometry ExportWorkspaceIcon = Geometry.Parse("M3 11 V16 H15 V11 M9 12 V2 M5 6 L9 2 L13 6");
    private static readonly Geometry RenameWorkspaceIcon = Geometry.Parse("M3 12 L12 3 L15 6 L6 15 H3 Z M10 5 L13 8");
    private List<Workspace> _workspaces = [];
    private Workspace _activeWorkspace = null!;
    private bool _restoringWorkspace;
    private bool _loadingProto;
    private Workspace? _workspaceToEdit;
    private Control? _workspaceDialogOpener;
    private ColumnDefinition WorkspacesColumn => MainLayout.ColumnDefinitions[0];

    private sealed class WorkspaceFile
    {
        public string Theme { get; set; } = "Dark";
        public bool ShowSeasonalEffects { get; set; }
        public double? SidebarWidth { get; set; }
        public Guid ActiveWorkspaceId { get; set; }
        public List<Workspace>? Workspaces { get; set; }
    }

    private sealed class Workspace
    {
        public Guid Id { get; init; } = Guid.NewGuid();
        public string Name { get; set; } = "Default";
        public bool IsExpanded { get; set; } = true;
        public WorkspaceState State { get; set; } = new();
        [JsonIgnore]
        public List<ProtoDocument> Documents { get; } = [];
        [JsonIgnore]
        public List<SavedProto> UnreadableProtos { get; } = [];
    }

    private static List<SavedProto> GetSavedProtos(Workspace workspace) =>
        [.. workspace.Documents.Select(ToSavedProto), .. workspace.UnreadableProtos];

    private void RestoreWorkspaces()
    {
        var saved = new WorkspaceFile();
        var migrated = false;
        string? error = null;
        var missingProtos = false;

        if (File.Exists(_statePath))
        {
            try
            {
                var json = File.ReadAllText(_statePath);
                saved = JsonSerializer.Deserialize<WorkspaceFile>(json) ?? new();
                if (saved.Workspaces is null)
                {
                    saved.Workspaces = [new Workspace { State = JsonSerializer.Deserialize<WorkspaceState>(json) ?? new() }];
                    migrated = true;
                }

                foreach (var workspace in saved.Workspaces)
                {
                    foreach (var proto in workspace.State.Protos)
                    {
                        try
                        {
                            workspace.Documents.Add(ReadSavedProto(proto, workspace.State.Protos));
                        }
                        catch
                        {
                            workspace.UnreadableProtos.Add(proto);
                            missingProtos = true;
                        }
                    }
                }
                _workspaces = saved.Workspaces;
            }
            catch (Exception ex)
            {
                error = $"Could not load local settings: {ex.Message}";
            }
        }
        else
        {
            var workspace = new Workspace();
            workspace.Documents.Add(ParseProto("sample.proto", null, SampleProto));
            _workspaces.Add(workspace);
        }

        if (_workspaces.Count == 0) _workspaces.Add(new Workspace());
        if (saved.SidebarWidth is { } width && double.IsFinite(width) && width > 0)
            WorkspacesColumn.Width = new GridLength(Math.Clamp(width, WorkspacesColumn.MinWidth, WorkspacesColumn.MaxWidth));
        _isLightTheme = string.Equals(saved.Theme, "Light", StringComparison.OrdinalIgnoreCase);
        _showSeasonalEffects = saved.ShowSeasonalEffects;
        ApplyTheme();
        _activeWorkspace = _workspaces.Find(workspace => workspace.Id == saved.ActiveWorkspaceId) ?? _workspaces[0];
        ApplyWorkspace();
        RenderProtoTree();
        if (error is not null) SetStatus(error, "ErrorBrush");
        else if (missingProtos) SetStatus("Some saved .proto files could not be read", "WarningBrush");
        if (migrated && error is null) ScheduleStateSave();
    }

    private void ApplyWorkspace()
    {
        _restoringWorkspace = true;
        try
        {
            var state = _activeWorkspace.State;
            ClearProtoError();
            ClearMethodSelection();
            _requestDrafts.Clear();
            _editorSplits.Clear();
            _stackEditors = state.StackEditors;
            foreach (var (key, ratio) in state.EditorSplits ?? [])
                if (double.IsFinite(ratio) && ratio is > 0 and < 1) _editorSplits[key] = ratio;
            HorizontalLayoutOption.IsChecked = !_stackEditors;
            VerticalLayoutOption.IsChecked = _stackEditors;
            ApplyEditorLayout();

            _metadata.Clear();
            _metadata.AddRange(state.Metadata ?? []);
            RenderMetadataRows();
            MetadataExpander.IsExpanded = false;
            _serverCertificate = state.ServerCertificate;
            if (_serverCertificate is not null)
            {
                try
                {
                    using var certificate = LoadCertificate(Convert.FromBase64String(_serverCertificate.DataBase64));
                    _serverCertificate.Details = DescribeCertificate(certificate);
                }
                catch { _serverCertificate = null; }
            }
            AddressBox.Text = state.Address;
            AddressTlsSwitch.IsChecked = UsesTls(state.Address);
            NormalizeAddressInput();
            UpdateCertificateUi();
            RestoreRequestDrafts(state);
            if (_selectedMethod is null) SetStatus($"Workspace: {_activeWorkspace.Name}", "SecondaryTextBrush");
        }
        finally
        {
            _restoringWorkspace = false;
        }
    }

    private bool CanManageWorkspaces => !_isClosed && !_loadingProto && _callCancellation is null && _savedRequestsRun is null;

    private bool ActivateWorkspace(Workspace workspace)
    {
        if (!CanManageWorkspaces) return false;
        if (ReferenceEquals(workspace, _activeWorkspace)) return true;

        CaptureWorkspace();
        _activeWorkspace = workspace;
        ApplyWorkspace();
        ScheduleSelectedRpcReveal();
        UpdateActiveWorkspaceHighlight();
        ScheduleStateSave();
        return true;
    }

    private TreeViewItem CreateWorkspaceNode(Workspace workspace)
    {
        var title = new TextBlock
        {
            Classes = { "workspaceTitle" },
            Text = workspace.Name,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        ToolTip.SetTip(title, workspace.Name);
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("2,*,Auto"), ColumnSpacing = 4 };
        Grid.SetColumn(title, 1);
        header.Children.Add(title);

        var actions = new Button { Margin = new Thickness(0, 0, SidebarActionRightInset, 0) };
        var openProto = CreateIconMenuItem("Open .proto", OpenProtoIcon);
        var reflect = CreateIconMenuItem("Load from server", ImportWorkspaceIcon);
        var refresh = CreateIconMenuItem("Refresh from server", RefreshWorkspaceIcon);
        refresh.IsEnabled = workspace.Documents.Any(document => document.Reflection is not null);
        var export = CreateIconMenuItem("Export", ExportWorkspaceIcon);
        var rename = CreateIconMenuItem("Rename", RenameWorkspaceIcon);
        var delete = CreateIconMenuItem("Delete", TrashIcon, destructive: true);
        openProto.Click += async (_, _) => await OpenProtoInWorkspaceAsync(workspace);
        reflect.Click += async (_, _) => await OpenReflectionAsync(workspace);
        refresh.Click += async (_, _) => await RefreshReflectionAsync(workspace);
        export.Click += async (_, _) => await ExportWorkspaceAsync(workspace);
        rename.Click += (_, _) => ShowWorkspaceDialog(actions, workspace);
        delete.Click += (_, _) => ShowWorkspaceDialog(actions, workspace, delete: true);
        ConfigureWorkspaceMenu(actions, $"Actions for workspace {workspace.Name}", openProto, reflect, refresh, export, rename, delete);
        Grid.SetColumn(actions, 2);
        header.Children.Add(actions);
        header.Children.Add(CreateSelectionIndicator("workspaceIndicator"));
        var root = new TreeViewItem
        {
            Classes = { "protoBranch" },
            Header = header,
            Tag = workspace,
            IsExpanded = workspace.IsExpanded
        };
        Avalonia.Automation.AutomationProperties.SetName(root, workspace.Name);
        root.PropertyChanged += (_, args) =>
        {
            if (args.Property != TreeViewItem.IsExpandedProperty) return;
            workspace.IsExpanded = root.IsExpanded;
            ScheduleStateSave();
        };
        root.KeyDown += (_, args) =>
        {
            if (args.Key != Key.Enter || !ReferenceEquals(args.Source, root)) return;
            ToggleWorkspaceNode(root, workspace);
            args.Handled = true;
        };
        return root;
    }

    private static Border CreateSelectionIndicator(string styleClass) => new()
    {
        Classes = { styleClass },
        Height = 14,
        CornerRadius = new CornerRadius(1),
        VerticalAlignment = VerticalAlignment.Center,
        IsHitTestVisible = false
    };

    private void InitializeWorkspacesMenu()
    {
        // The workspace rows already have a one-DIP border around the header.
        WorkspacesMenuButton.Margin = new Thickness(0, 0, SidebarActionRightInset + 1, 0);
        var create = CreateIconMenuItem("New workspace", NewWorkspaceIcon);
        var import = CreateIconMenuItem("Import workspace", ImportWorkspaceIcon);
        create.Click += (_, _) => ShowWorkspaceDialog(WorkspacesMenuButton);
        import.Click += async (_, _) => await ImportWorkspaceAsync();
        ConfigureWorkspaceMenu(WorkspacesMenuButton, "Manage workspaces", create, import);
    }

    private static void ConfigureWorkspaceMenu(Button button, string name, params MenuItem[] items)
    {
        var dots = new StackPanel { Spacing = 2, IsHitTestVisible = false };
        for (var i = 0; i < 3; i++)
            dots.Children.Add(new Ellipse { Classes = { "workspaceMenuDot" }, Width = 2.5, Height = 2.5 });
        button.Classes.Add("fileAction");
        button.Content = dots;
        ToolTip.SetTip(button, name);
        Avalonia.Automation.AutomationProperties.SetName(button, name);

        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        foreach (var item in items) menu.Items.Add(item);
        button.Flyout = menu;
    }

    private static MenuItem CreateIconMenuItem(object label, Geometry icon, bool destructive = false) => new()
    {
        Header = label,
        FontSize = 12,
        MinHeight = 28,
        Padding = new Thickness(8, 4),
        [!MenuItem.ForegroundProperty] = new DynamicResourceExtension(destructive ? "ErrorBrush" : "ControlTextBrush"),
        Icon = new IconPath
        {
            Data = icon,
            Width = 13,
            Height = 13,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.2,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            [!IconPath.StrokeProperty] = new DynamicResourceExtension(destructive ? "ErrorBrush" : "SecondaryTextBrush")
        }
    };

    private void ToggleWorkspaceNode(TreeViewItem node, Workspace workspace)
    {
        var wasActive = ReferenceEquals(workspace, _activeWorkspace);
        if (ActivateWorkspace(workspace)) node.IsExpanded = !wasActive || !node.IsExpanded;
    }

    private void UpdateActiveWorkspaceHighlight()
    {
        foreach (var root in ServiceTree.Items.OfType<TreeViewItem>())
            root.Classes.Set("activeWorkspace", ReferenceEquals(root.Tag, _activeWorkspace));
    }

    private void ScheduleSelectedRpcReveal() =>
        Dispatcher.UIThread.Post(() => ExpandSelectedProtoBranch(reveal: true), DispatcherPriority.Loaded);

    private void ExpandSelectedProtoBranch(bool reveal = false)
    {
        if (_isClosed || _selectedDocument is null || _selectedMethod is null) return;
        var root = ServiceTree.Items.OfType<TreeViewItem>()
            .FirstOrDefault(node => ReferenceEquals(node.Tag, _activeWorkspace));
        if (root is null) return;
        var file = root.Items.OfType<TreeViewItem>()
            .FirstOrDefault(node => ReferenceEquals(node.Tag, _selectedDocument));
        if (file is null) return;
        file.IsExpanded = true;
        var service = file.Items.OfType<TreeViewItem>().FirstOrDefault(node => Equals(node.Tag, _selectedMethod.Service));
        if (service is null) return;
        service.IsExpanded = true;
        if (!reveal) return;

        var method = service.Items.OfType<TreeViewItem>().FirstOrDefault(node =>
            node.Header is Button { Tag: BoundMethod bound } && ReferenceEquals(bound.Method, _selectedMethod));
        if (method is null) return;
        root.IsExpanded = true;
        ServiceTree.UpdateLayout();
        method.BringIntoView();
    }

    private void ShowWorkspaceDialog(Control? opener, Workspace? workspace = null, bool delete = false)
    {
        if (!CanManageWorkspaces) return;
        _workspaceDialogOpener = opener;
        _workspaceToEdit = workspace;
        WorkspaceDialogTitle.Text = delete ? "Delete workspace?" : workspace is null ? "New workspace" : "Rename workspace";
        WorkspaceDialogMessage.Text = delete
            ? $"Delete “{workspace!.Name}” and its saved schemas, settings and drafts?"
            : "";
        WorkspaceDialogMessage.IsVisible = delete;
        WorkspaceNameInput.IsVisible = !delete;
        WorkspaceNameInput.Text = workspace?.Name ?? "";
        WorkspaceNameError.IsVisible = false;
        WorkspaceDialogApply.Content = delete ? "Delete" : workspace is null ? "Create" : "Rename";
        WorkspaceDialogApply.Classes.Set("destructiveAction", delete);
        WorkspaceDialog.IsVisible = true;
        if (delete) WorkspaceDialogCancel.Focus();
        else
        {
            WorkspaceNameInput.Focus();
            WorkspaceNameInput.SelectAll();
        }
    }

    private void CloseWorkspaceDialog()
    {
        WorkspaceDialog.IsVisible = false;
        _workspaceToEdit = null;
        if (_workspaceDialogOpener?.GetVisualRoot() is not null) _workspaceDialogOpener.Focus();
        _workspaceDialogOpener = null;
    }

    private void CancelWorkspaceDialog_Click(object? sender, RoutedEventArgs e) => CloseWorkspaceDialog();

    private void WorkspaceDialog_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CloseWorkspaceDialog();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && WorkspaceNameInput.IsFocused)
        {
            ApplyWorkspaceDialog_Click(WorkspaceDialogApply, e);
            e.Handled = true;
        }
    }

    private async void ApplyWorkspaceDialog_Click(object? sender, RoutedEventArgs e)
    {
        if (!WorkspaceDialog.IsVisible || !CanManageWorkspaces) return;
        var previousWorkspace = _activeWorkspace;
        var workspace = _workspaceToEdit;
        if (WorkspaceDialogMessage.IsVisible)
        {
            if (workspace is null) return;
            var index = _workspaces.IndexOf(workspace);
            _workspaces.RemoveAt(index);
            if (_workspaces.Count == 0) _workspaces.Add(new Workspace());
            if (ReferenceEquals(workspace, _activeWorkspace))
            {
                _activeWorkspace = _workspaces[Math.Min(index, _workspaces.Count - 1)];
                ApplyWorkspace();
            }
        }
        else
        {
            var name = WorkspaceNameInput.Text?.Trim() ?? "";
            if (name.Length == 0)
            {
                WorkspaceNameError.IsVisible = true;
                WorkspaceNameInput.Focus();
                return;
            }
            if (workspace is null)
            {
                workspace = new Workspace { Name = name };
                _workspaces.Add(workspace);
                ActivateWorkspace(workspace);
            }
            else workspace.Name = name;
        }

        CloseWorkspaceDialog();
        RenderProtoTree();
        ExpandSelectedProtoBranch();
        ServiceTree.Items.OfType<TreeViewItem>()
            .First(node => ReferenceEquals(node.Tag, _activeWorkspace)).Focus();
        if (!ReferenceEquals(previousWorkspace, _activeWorkspace)) ScheduleSelectedRpcReveal();
        try { await SaveStateAsync(); }
        catch (Exception ex) { SetStatus($"Could not save workspaces: {ex.Message}", "ErrorBrush"); }
    }
}
