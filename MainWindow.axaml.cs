using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.Styling;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.VisualTree;
using Grpc.Core;
using IconPath = Avalonia.Controls.Shapes.Path;

namespace GrpcTester;

public partial class MainWindow : Window
{
    private static readonly JsonSerializerOptions StateJsonOptions = new() { WriteIndented = true };
    private static readonly StringComparison SourcePathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static readonly Geometry PreviewFileIcon = Geometry.Parse("M2 1 H11 L16 6 V17 H2 Z M11 1 V6 H16 M6 9 H12 M6 13 H12");
    private static readonly Geometry TrashIcon = Geometry.Parse("M2 5 H16 M4 5 L5 17 H13 L14 5 M6 5 V1 H12 V5 M7.5 8 V14 M10.5 8 V14");
    private readonly List<ProtoDocument> _documents = [];
    private readonly List<MetadataEntry> _metadata = [];
    private readonly List<string> _streamRequests = [];
    private readonly List<string> _streamResponses = [];
    private readonly Dictionary<MethodKey, SavedRequestDraft> _requestDrafts = [];
    private readonly Dictionary<string, double> _editorSplits = [];
    private readonly string _statePath;
    private readonly SemaphoreSlim _saveLock = new(1, 1);
    private ProtoDocument? _selectedDocument;
    private ServiceMethod? _selectedMethod;
    private CancellationTokenSource? _stateSaveCancellation;
    private object? _callButtonDefaultContent;
    private SavedCertificate? _serverCertificate;
    private int _selectedStreamRequest;
    private int _selectedStreamResponse;
    private GrpcDuplexSession? _activeDuplexSession;
    private long _duplexStartedAt;
    private bool _isLightTheme;
    private bool _stackEditors;
    private bool _isClosed;
    private Button? _previewOpener;
    private sealed record ErrorSource(string Name, string Content, int Line, int Column);
    private ErrorSource? _errorSource;

    private readonly string _applicationVersion = typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";

    public MainWindow() : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GrpcTester", "settings.json"))
    {
    }

    private MainWindow(string statePath)
    {
        _statePath = statePath;
        InitializeComponent();
        RemoveCertificateIcon.Data = TrashIcon;
        ServiceTree.Tapped += ProtoTree_Tapped;
        InitializeTimestampInputs();
        ProtoPreview.AddHandler(KeyDownEvent, ProtoPreview_KeyDown, RoutingStrategies.Tunnel);
        Title = $"gRPC Tester v{_applicationVersion}";
        AboutVersion.Text = Title;
        _callButtonDefaultContent = CallButton.Content;
        RestoreState();
        ThemeSwitch.IsChecked = _isLightTheme;
        ThemeSwitch.IsCheckedChanged += ThemeSwitch_Changed;
        HorizontalLayoutOption.IsChecked = !_stackEditors;
        VerticalLayoutOption.IsChecked = _stackEditors;
        ApplyEditorLayout();
        HorizontalLayoutOption.IsCheckedChanged += EditorLayoutOption_Changed;
        VerticalLayoutOption.IsCheckedChanged += EditorLayoutOption_Changed;
        UpdateCertificateUi();
        CertificateButton.PointerEntered += (_, _) => UpdateCertificateUi();
        Activated += (_, _) => UpdateCertificateUi();
        AddressTlsSwitch.IsCheckedChanged += AddressTlsSwitch_Changed;
        RenderMetadataRows();
        AddressBox.TextChanged += AddressBox_TextChanged;
        StreamRequestEditor.TextChanged += StreamRequestEditor_TextChanged;
        RequestEditor.TextChanged += (_, _) =>
        {
            UpdateJsonAnnotations(RequestEditor, response: false);
            if (_selectedMethod is { ClientStreaming: false, ServerStreaming: false }) ScheduleStateSave();
        };
        StreamRequestEditor.TextChanged += (_, _) => UpdateJsonAnnotations(StreamRequestEditor, response: false);
        ResponseEditor.TextChanged += (_, _) => UpdateJsonAnnotations(ResponseEditor, response: true);
        StreamResponseEditor.TextChanged += (_, _) => UpdateJsonAnnotations(StreamResponseEditor, response: true);
        foreach (var divider in new[] { UnaryDivider, StreamDivider })
        {
            divider.DragCompleted += (_, _) => ScheduleStateSave();
            divider.AddHandler(KeyUpEvent, EditorDivider_KeyUp, handledEventsToo: true);
        }
        Closing += SaveStateOnClosing;
        Closed += (_, _) =>
        {
            _isClosed = true;
            _activeDuplexSession?.Dispose();
        };
    }

    private void RestoreState()
    {
        if (!File.Exists(_statePath))
        {
            _documents.Add(ParseProto("sample.proto", null, SampleProto));
            RenderProtoTree();
            return;
        }

        try
        {
            var state = JsonSerializer.Deserialize<AppState>(File.ReadAllText(_statePath)) ?? new AppState();
            _isLightTheme = string.Equals(state.Theme, "Light", StringComparison.OrdinalIgnoreCase);
            ApplyTheme();
            _stackEditors = state.StackEditors;
            foreach (var (key, ratio) in state.EditorSplits ?? [])
                if (double.IsFinite(ratio) && ratio is > 0 and < 1) _editorSplits[key] = ratio;
            AddressBox.Text = state.Address;
            NormalizeAddressInput();
            _metadata.AddRange(state.Metadata ?? []);
            if (state.ServerCertificate is not null)
            {
                try
                {
                    using var certificate = LoadCertificate(Convert.FromBase64String(state.ServerCertificate.DataBase64));
                    state.ServerCertificate.Details = DescribeCertificate(certificate);
                    _serverCertificate = state.ServerCertificate;
                }
                catch { _serverCertificate = null; }
            }
            foreach (var saved in state.Protos)
            {
                try { _documents.Add(ParseProto(saved.Name, saved.SourcePath, saved.Content, state.Protos, saved.Imports)); }
                catch { /* Skip a damaged proto file and keep the other saved entries available. */ }
            }
            RestoreRequestDrafts(state);
            RenderProtoTree();
            if (_documents.Count != state.Protos.Count)
                SetStatus("Some saved .proto files could not be read", "WarningBrush");
        }
        catch (Exception ex)
        {
            AddressBox.Text = "localhost:50051";
            AddressTlsSwitch.IsChecked = false;
            RenderProtoTree();
            SetStatus($"Could not load local settings: {ex.Message}", "ErrorBrush");
        }
    }

    private void Settings_Click(object? sender, RoutedEventArgs e)
    {
        SetSettingsVisible(!SettingsLayer.IsVisible);
    }

    private void SetSettingsVisible(bool visible)
    {
        AboutDetails.IsVisible = false;
        SettingsLayer.IsVisible = visible;
        if (visible) ThemeSwitch.Focus();
        else SettingsButton.Focus();
    }

    private void SettingsBackdrop_Pressed(object? sender, Avalonia.Input.PointerPressedEventArgs e)
    {
        e.Handled = true;
        SetSettingsVisible(false);
    }

    private void Settings_KeyDown(object? sender, Avalonia.Input.KeyEventArgs e)
    {
        if (e.Key != Avalonia.Input.Key.Escape) return;
        e.Handled = true;
        SetSettingsVisible(false);
    }

    private async void ThemeSwitch_Changed(object? sender, RoutedEventArgs e)
    {
        var light = ThemeSwitch.IsChecked == true;
        if (_isLightTheme == light) return;
        _isLightTheme = light;
        ApplyTheme();
        await SaveStateAsync();
    }

    private void ApplyTheme()
    {
        if (Application.Current is not null)
            Application.Current.RequestedThemeVariant = _isLightTheme ? ThemeVariant.Light : ThemeVariant.Dark;
    }

    private async void EditorLayoutOption_Changed(object? sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { IsChecked: true }) return;
        var stacked = sender == VerticalLayoutOption;
        if (_stackEditors == stacked) return;
        CaptureEditorSplits();
        _stackEditors = stacked;
        ApplyEditorLayout();
        try { await SaveStateAsync(); }
        catch (Exception ex) { SetStatus($"Could not save editor layout: {ex.Message}", "ErrorBrush"); }
    }

    private void ApplyEditorLayout()
    {
        ArrangeEditorPanes(UnaryBody, UnaryDivider, UnaryResponsePane, _stackEditors, SplitRatio(streaming: false));
        ArrangeEditorPanes(StreamingBody, StreamDivider, StreamResponsePane, _stackEditors, SplitRatio(streaming: true));
        Grid.SetIsSharedSizeScope(StreamingBody, !_stackEditors);
    }

    private string SplitKey(bool streaming) => (_stackEditors, streaming) switch
    {
        (false, false) => "HorizontalUnary",
        (false, true) => "HorizontalStream",
        (true, false) => "VerticalUnary",
        (true, true) => "VerticalStream"
    };

    private double SplitRatio(bool streaming) => _editorSplits.GetValueOrDefault(SplitKey(streaming), 0.5);

    private void CaptureEditorSplits()
    {
        Capture(UnaryBody, streaming: false);
        Capture(StreamingBody, streaming: true);

        void Capture(Grid body, bool streaming)
        {
            var request = _stackEditors ? body.RowDefinitions[0].Height : body.ColumnDefinitions[0].Width;
            var response = _stackEditors ? body.RowDefinitions[2].Height : body.ColumnDefinitions[2].Width;
            if (request.IsStar && response.IsStar && request.Value > 0 && response.Value > 0)
                _editorSplits[SplitKey(streaming)] = request.Value / (request.Value + response.Value);
        }
    }

    private void EditorDivider_KeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down) ScheduleStateSave();
    }

    private static void ArrangeEditorPanes(Grid body, GridSplitter divider, Grid response, bool stacked, double ratio)
    {
        body.RowDefinitions = new RowDefinitions(stacked ? "*,12,*" : "*");
        body.ColumnDefinitions = new ColumnDefinitions(stacked ? "*" : "*,12,*");
        var requestSize = new GridLength(ratio, GridUnitType.Star);
        var responseSize = new GridLength(1 - ratio, GridUnitType.Star);
        if (stacked)
        {
            body.RowDefinitions[0].MinHeight = body.RowDefinitions[2].MinHeight = 120;
            body.RowDefinitions[0].Height = requestSize;
            body.RowDefinitions[2].Height = responseSize;
        }
        else
        {
            body.ColumnDefinitions[0].MinWidth = body.ColumnDefinitions[2].MinWidth = 240;
            body.ColumnDefinitions[0].Width = requestSize;
            body.ColumnDefinitions[2].Width = responseSize;
        }

        divider.ResizeDirection = stacked ? GridResizeDirection.Rows : GridResizeDirection.Columns;
        divider.Classes.Set("stacked", stacked);
        Grid.SetRow(divider, stacked ? 1 : 0);
        Grid.SetColumn(divider, stacked ? 0 : 1);
        Grid.SetRow(response, stacked ? 2 : 0);
        Grid.SetColumn(response, stacked ? 0 : 2);
    }

    private void About_Click(object? sender, RoutedEventArgs e)
    {
        AboutDetails.IsVisible = true;
        AboutBackButton.Focus();
    }

    private void AboutBack_Click(object? sender, RoutedEventArgs e)
    {
        AboutDetails.IsVisible = false;
        AboutButton.Focus();
    }

    private async void AddCertificate_Click(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select a server or CA certificate",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("X.509 certificates") { Patterns = ["*.pem", "*.crt", "*.cer", "*.der"] }]
        });
        if (files.Count == 0) return;
        try
        {
            var bytes = await File.ReadAllBytesAsync(files[0].Path.LocalPath);
            using var certificate = LoadCertificate(bytes);
            _serverCertificate = new SavedCertificate
            {
                Name = files[0].Name,
                DataBase64 = Convert.ToBase64String(certificate.RawData),
                Details = DescribeCertificate(certificate)
            };
            UpdateCertificateUi();
            await SaveStateAsync();
            SetStatus($"Certificate {files[0].Name} added for TLS validation", "SuccessBrush");
        }
        catch (Exception ex) { SetStatus($"Could not load certificate: {ex.Message}", "ErrorBrush"); }
    }

    private async void RemoveCertificate_Click(object? sender, RoutedEventArgs e)
    {
        _serverCertificate = null;
        UpdateCertificateUi();
        await SaveStateAsync();
        SetStatus("Custom certificate removed", "SecondaryTextBrush");
    }

    private void UpdateCertificateUi()
    {
        var tls = AddressTlsSwitch.IsChecked == true;
        CertificateButton.IsVisible = tls;
        CertificateButtonLabel.Text = _serverCertificate?.Name ?? "Add certificate";
        RemoveCertificateButton.IsVisible = tls && _serverCertificate is not null;
        var warning = tls && _serverCertificate is not null ? GetCertificateWarning(_serverCertificate) : null;
        CertificateButtonLabel.Classes.Set("certificateWarning", warning is not null);
        var warningText = warning is null ? "" : $"{warning}\n\n";
        ToolTip.SetTip(CertificateButton, _serverCertificate is null
            ? "Add a root CA or self-signed server certificate"
            : new TextBlock
            {
                Text = $"{warningText}{_serverCertificate.Details}\nClick to replace the certificate.",
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 440
            });
    }

    private string? GetCertificateWarning(SavedCertificate saved)
    {
        using var certificate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(saved.DataBase64));
        var warnings = new List<string>(2);
        if (DateTime.UtcNow > certificate.NotAfter.ToUniversalTime())
            warnings.Add($"Certificate expired on {certificate.NotAfter.ToString("d", CultureInfo.CurrentCulture)}.");

        if (!IsCaCertificate(certificate) && Uri.TryCreate(GetServerAddress(), UriKind.Absolute, out var endpoint))
        {
            try
            {
                if (!certificate.MatchesHostname(endpoint.IdnHost))
                    warnings.Add($"Certificate does not match the host {endpoint.Host}.");
            }
            catch (Exception ex) when (ex is ArgumentException or UriFormatException)
            {
                // Skip hostname matching while the address is incomplete or invalid.
            }
            catch (CryptographicException)
            {
                warnings.Add("The host names in this certificate could not be read.");
            }
        }

        return warnings.Count == 0 ? null : string.Join("\n", warnings);
    }

    private static bool IsCaCertificate(X509Certificate2 certificate) =>
        certificate.Extensions.OfType<X509BasicConstraintsExtension>().Any(extension => extension.CertificateAuthority);

    private static string DescribeCertificate(X509Certificate2 certificate)
    {
        var hosts = "Not specified";
        if (IsCaCertificate(certificate))
        {
            hosts = "No specific host (CA certificate)";
        }
        else
        {
            var names = certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>()
                .SelectMany(extension => extension.EnumerateDnsNames()
                    .Concat(extension.EnumerateIPAddresses().Select(address => address.ToString())))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (names.Length > 0)
                hosts = string.Join(", ", names);
            else if (certificate.GetNameInfo(X509NameType.DnsName, forIssuer: false) is { Length: > 0 } dnsName)
                hosts = dnsName;
        }

        var issuer = string.IsNullOrWhiteSpace(certificate.Issuer) ? "Not specified" : certificate.Issuer;
        var expiry = certificate.NotAfter.ToString("d", CultureInfo.CurrentCulture);
        return $"Hosts: {hosts}\nIssued by: {issuer}\nValid until: {expiry}";
    }

    private static X509Certificate2 LoadCertificate(byte[] bytes)
    {
        var text = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
        return text.StartsWith("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal)
            ? X509Certificate2.CreateFromPem(text)
            : X509CertificateLoader.LoadCertificate(bytes);
    }

    private async void LoadProto_Click(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open a Protocol Buffers file",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Protocol Buffers") { Patterns = ["*.proto"] }]
        });
        if (files.Count == 0) return;

        await LoadProtoAsync(files[0].Name, files[0].Path.LocalPath);
    }

    private async Task LoadProtoAsync(string name, string sourcePath)
    {
        ProtoDocument document;
        try
        {
            var content = await File.ReadAllTextAsync(sourcePath);
            var workspace = _documents.Select(ToSavedProto).ToArray();
            document = await Task.Run(() => ParseProto(name, sourcePath, content, workspace));
        }
        catch (Exception ex)
        {
            ProtoErrorTitle.Text = $"Could not load {name}";
            ProtoErrorDetails.Text = ex.Message;
            _errorSource = (ex as SchemaException)?.SourceLocation;
            ShowProtoErrorButton.IsVisible = _errorSource is not null;
            ProtoErrorNotice.IsVisible = true;
            SetStatus(ProtoErrorTitle.Text, "ErrorBrush");
            return;
        }

        ClearProtoError();
        var existing = _documents.FindIndex(x => string.Equals(x.SourcePath, sourcePath, SourcePathComparison));
        if (existing >= 0) _documents[existing] = document;
        else _documents.Add(document);
        RenderProtoTree();
        try
        {
            await SaveStateAsync();
            SetStatus($"Loaded {document.Name} · methods: {document.Methods.Count}", "SuccessBrush");
        }
        catch (Exception ex) { SetStatus($"Loaded {name}, but could not save workspace: {ex.Message}", "WarningBrush"); }
    }

    private void ClearProtoError()
    {
        ProtoErrorNotice.IsVisible = false;
        _errorSource = null;
    }

    private void DismissProtoError_Click(object? sender, RoutedEventArgs e) => ClearProtoError();

    private void ShowProtoError_Click(object? sender, RoutedEventArgs e)
    {
        if (_errorSource is { } source)
            OpenProtoPreview(ShowProtoErrorButton, source.Name, source.Content, source.Line, source.Column);
    }

    private void UpdateFileLabel()
    {
        FileLabel.Text = _selectedDocument?.Name ?? _documents.Count switch
        {
            0 => "No file loaded",
            1 => _documents[0].Name,
            _ => $"{_documents.Count} files loaded"
        };
    }

    private void RenderProtoTree()
    {
        UpdateFileLabel();
        ServiceTree.Items.Clear();
        foreach (var document in _documents)
        {
            var fileHeader = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 4 };
            fileHeader.Children.Add(new TextBlock { Text = "▣", [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("InfoBrush"), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
            fileHeader.Children.Add(new TextBlock { Text = document.Name, FontSize = 12, FontWeight = FontWeight.SemiBold,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Width = 116 });
            var fileActions = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 1 };
            fileActions.Children.Add(CreateProtoFileAction(
                document, PreviewFileIcon, "previewFile", "View .proto source", $"View source of {document.Name}", PreviewProto_Click));
            fileActions.Children.Add(CreateProtoFileAction(
                document, TrashIcon, "removeFile", "Remove .proto file", $"Remove {document.Name}", RemoveProto_Click));
            fileHeader.Children.Add(fileActions);

            var fileSelected = ReferenceEquals(_selectedDocument, document);
            var fileNode = new TreeViewItem { Classes = { "protoBranch" }, Header = fileHeader, IsExpanded = fileSelected, Tag = document };
            foreach (var group in document.Methods.GroupBy(x => x.Service))
            {
                var serviceHeader = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8 };
                serviceHeader.Children.Add(new TextBlock { Text = "▣", FontSize = 11, [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("ServiceBrush"),
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
                serviceHeader.Children.Add(new TextBlock { Text = group.Key, FontSize = 12, FontWeight = FontWeight.SemiBold,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
                var serviceNode = new TreeViewItem { Classes = { "protoBranch" }, Header = serviceHeader,
                    IsExpanded = fileSelected && _selectedMethod?.Service == group.Key };
                foreach (var method in group)
                {
                    var methodHeader = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8 };
                    methodHeader.Children.Add(new TextBlock { Text = "↳", FontSize = 14, [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("SuccessBrush"),
                        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
                    methodHeader.Children.Add(new TextBlock { Text = method.Name, FontSize = 12, FontWeight = FontWeight.SemiBold,
                        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
                    var methodButton = new Button { Content = methodHeader, Tag = new BoundMethod(document, method),
                        HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                        Padding = new Avalonia.Thickness(6, 5), [!Button.BackgroundProperty] = new DynamicResourceExtension("PanelBrush"), BorderThickness = new Avalonia.Thickness(0),
                        FontSize = 12, FontWeight = FontWeight.SemiBold };
                    methodButton.Click += Method_Click;
                    serviceNode.Items.Add(new TreeViewItem { Header = methodButton, IsExpanded = false });
                }
                fileNode.Items.Add(serviceNode);
            }
            if (document.Methods.Count == 0)
                fileNode.Items.Add(new TreeViewItem { Header = new TextBlock { Text = "No services found", FontSize = 11, [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HintBrush") }, IsExpanded = false });

            ServiceTree.Items.Add(fileNode);
        }
        if (_documents.Count == 0)
            ServiceTree.Items.Add(new TextBlock { Text = "Load a .proto file to get started", FontSize = 11, [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HintBrush"), Margin = new Avalonia.Thickness(5, 8) });
    }

    private static void ProtoTree_Tapped(object? sender, TappedEventArgs e)
    {
        for (var visual = e.Source as Visual; visual is not null && visual != sender; visual = visual.GetVisualParent())
        {
            if (visual is Button) return;
            if (visual is not TreeViewItem node) continue;
            if (node.Classes.Contains("protoBranch") && node.ItemCount > 0)
            {
                node.IsExpanded = !node.IsExpanded;
                e.Handled = true;
            }
            return;
        }
    }

    private static Button CreateProtoFileAction(
        ProtoDocument document, Geometry icon, string actionClass, string tooltip, string accessibleName, EventHandler<RoutedEventArgs> onClick)
    {
        var button = new Button
        {
            Classes = { "fileAction", actionClass },
            Tag = document,
            Content = new IconPath
            {
                Classes = { "fileActionIcon" },
                Data = icon,
                Stretch = Stretch.Uniform,
                StrokeThickness = 1.2,
                StrokeLineCap = PenLineCap.Round,
                StrokeJoin = PenLineJoin.Round
            }
        };
        ToolTip.SetTip(button, tooltip);
        Avalonia.Automation.AutomationProperties.SetName(button, accessibleName);
        button.Click += onClick;
        return button;
    }

    private void RenderMetadataRows()
    {
        MetadataRows.Children.Clear();
        MetadataCount.Text = _metadata.Count.ToString();
        foreach (var item in _metadata)
        {
            var row = new Grid { ColumnDefinitions = new Avalonia.Controls.ColumnDefinitions("1.1*,2*,Auto"), ColumnSpacing = 8 };
            var keyBox = new TextBox { Text = item.Key, Watermark = "key (e.g. authorization)" };
            var valueBox = new TextBox { Text = item.Value, Watermark = "value" };
            Grid.SetColumn(valueBox, 1);
            keyBox.TextChanged += (_, _) => { item.Key = keyBox.Text ?? ""; ScheduleStateSave(); };
            valueBox.TextChanged += (_, _) => { item.Value = valueBox.Text ?? ""; ScheduleStateSave(); };
            var remove = new Button { Content = "×", Padding = new Avalonia.Thickness(9, 5), [!Button.ForegroundProperty] = new DynamicResourceExtension("ErrorBrush"),
                [!Button.BackgroundProperty] = new DynamicResourceExtension("ControlBrush"), BorderThickness = new Avalonia.Thickness(0) };
            ToolTip.SetTip(remove, "Remove metadata");
            Grid.SetColumn(remove, 2);
            remove.Click += (_, _) => { _metadata.Remove(item); RenderMetadataRows(); ScheduleStateSave(); };
            row.Children.Add(keyBox);
            row.Children.Add(valueBox);
            row.Children.Add(remove);
            MetadataRows.Children.Add(row);
        }
    }

    private void AddMetadata_Click(object? sender, RoutedEventArgs e)
    {
        _metadata.Add(new MetadataEntry());
        RenderMetadataRows();
        MetadataExpander.IsExpanded = true;
        ScheduleStateSave();
    }

    private void PreviewProto_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ProtoDocument document } button) return;
        e.Handled = true;
        OpenProtoPreview(button, document.Name, document.Content);
    }

    private void OpenProtoPreview(Button opener, string name, string content, int errorLine = 0, int errorColumn = 0)
    {
        _previewOpener = opener;
        ResetProtoSearch(content);
        ProtoPreviewTitle.Text = errorLine > 0 ? $"{name} · line {errorLine}" : name;
        if (errorLine > 0 && errorColumn > 0) ProtoPreviewTitle.Text += $", column {errorColumn}";
        ProtoSource.Inlines = ProtoSyntax.Highlight(content);
        var lineCount = 0;
        foreach (var _ in content.AsSpan().EnumerateLines()) lineCount++;
        ProtoLineNumbers.Text = string.Join("\n", Enumerable.Range(1, lineCount));
        ProtoErrorLine.IsVisible = false;
        ProtoErrorColumn.IsVisible = false;
        ProtoSourceScroll.Offset = default;
        ProtoPreview.IsVisible = true;
        ProtoSource.Focus();
        if (errorLine <= 0) return;

        UpdateLayout();
        var lines = ProtoSource.TextLayout.TextLines;
        if (lines.Count == 0) return;
        var index = Math.Min(errorLine, lines.Count) - 1;
        var top = lines.Take(index).Sum(line => line.Height);
        ProtoErrorLine.Margin = new Thickness(0, top, 0, 0);
        ProtoErrorLine.Height = lines[index].Height;
        ProtoErrorLine.IsVisible = true;
        double scrollX = 0;
        if (errorColumn > 0 && errorLine <= lines.Count)
        {
            var line = lines[index];
            var length = line.Length - line.NewLineLength;
            var offset = Math.Clamp(errorColumn - 1, 0, length);
            var hit = new CharacterHit(line.FirstTextSourceIndex + offset);
            var x = line.GetDistanceFromCharacterHit(hit);
            var nextX = offset < length ? line.GetDistanceFromCharacterHit(line.GetNextCaretCharacterHit(hit)) : x;
            var left = Math.Min(x, nextX);
            ProtoErrorColumn.Margin = new Thickness(left, top, 0, 0);
            ProtoErrorColumn.Width = Math.Max(2, Math.Abs(nextX - x));
            ProtoErrorColumn.Height = line.Height;
            ProtoErrorColumn.IsVisible = true;
            var targetX = ProtoSource.Bounds.X + left;
            var viewportWidth = ProtoSourceScroll.Viewport.Width;
            if (targetX + ProtoErrorColumn.Width >= viewportWidth)
                scrollX = Math.Max(0, targetX - viewportWidth / 2);
        }
        ProtoSourceScroll.Offset = new Vector(scrollX, Math.Max(0, top - ProtoSourceScroll.Viewport.Height / 3));
    }

    private void CloseProtoPreview()
    {
        ProtoPreview.IsVisible = false;
        ResetProtoSearch(null);
        ProtoSource.ClearSelection();
        ProtoSource.Inlines?.Clear();
        ProtoLineNumbers.Text = null;
        _previewOpener?.Focus();
        _previewOpener = null;
    }

    private void CloseProtoPreview_Click(object? sender, RoutedEventArgs e) => CloseProtoPreview();

    private async void RemoveProto_Click(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { Tag: ProtoDocument document }) return;
        _documents.Remove(document);
        foreach (var key in _requestDrafts.Keys.Where(key => key.MatchesFile(document)).ToArray())
            _requestDrafts.Remove(key);
        if (ReferenceEquals(_selectedDocument, document) ||
            (document.SourcePath is not null && string.Equals(document.SourcePath, _selectedDocument?.SourcePath, SourcePathComparison)))
        {
            _selectedDocument = null;
            _selectedMethod = null;
            JsonFieldOverlay.SetAnnotations(StreamRequestEditor, null);
            JsonFieldOverlay.SetAnnotations(StreamResponseEditor, null);
            MethodTitle.Text = "Select a method";
            MethodSubtitle.Text = "Load a .proto file to browse its services and methods";
            RequestEditor.Text = "";
            ResponseEditor.Text = "";
            ResponseHint.Text = "· response will appear here";
        }
        RenderProtoTree();
        await SaveStateAsync();
        SetStatus($"Removed {document.Name}", "SecondaryTextBrush");
    }

    private void Method_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: BoundMethod bound }) return;
        SaveCurrentRequestDraft();
        var key = MethodKey.Create(bound.Document.SourcePath, bound.Document.Name, bound.Document.Package,
            bound.Method.Service, bound.Method.Name);
        SelectMethod(bound, _requestDrafts.GetValueOrDefault(key));
        ScheduleStateSave();
    }

    private void SelectMethod(BoundMethod bound, SavedRequestDraft? draft = null)
    {
        _selectedDocument = bound.Document;
        _selectedMethod = bound.Method;
        UpdateFileLabel();
        MethodTitle.Text = bound.Method.Name;
        MethodSubtitle.Text = $"{bound.Document.Name}  /  {bound.Method.Service}.{bound.Method.Name}  ·  {bound.Method.Input} → {bound.Method.Output}";
        var mockRequest = JsonSerializer.Serialize(CreateMock(bound.Document, bound.Method.Input, new HashSet<string>()), StateJsonOptions);
        var isStreaming = bound.Method.ClientStreaming || bound.Method.ServerStreaming;
        RequestEditor.Text = isStreaming ? mockRequest : draft?.Text ?? mockRequest;
        RequestHint.Text = bound.Document.Messages.TryGetValue(bound.Method.Input, out var inputMessage)
            ? string.Join(" · ", new[]
            {
                inputMessage.Fields.Any(x => x.OneofGroup is not null) ? "all oneof options are generated; the last populated option is sent" : null,
                inputMessage.Fields.Any(x => x.Optional) ? "remove an optional field to leave it unset" : null
            }.Where(x => x is not null)) is { Length: > 0 } hint ? $"· {hint}" : "· edit values before sending"
            : "· edit values before sending";
        ResponseEditor.Text = "";
        ResponseHint.Text = "· response will appear here";
        UnaryBody.IsVisible = !isStreaming;
        StreamingBody.IsVisible = isStreaming;
        var isDuplex = bound.Method.ClientStreaming && bound.Method.ServerStreaming;
        InteractiveStreamCheckBox.IsVisible = isDuplex;
        InteractiveStreamCheckBox.IsChecked = isDuplex;
        SendStreamMessageButton.IsVisible = isDuplex;
        SendStreamMessageButton.IsEnabled = false;
        UpdateCallButtonContent(isStreaming);
        _streamRequests.Clear();
        if (bound.Method.ClientStreaming)
        {
            if (draft?.StreamMessages is { Count: > 0 } messages) _streamRequests.AddRange(messages);
            else _streamRequests.Add(mockRequest);
        }
        _selectedStreamRequest = Math.Clamp(draft?.StreamTab ?? 0, 0, Math.Max(0, _streamRequests.Count - 1));
        StreamRequestEditor.Text = bound.Method.ClientStreaming
            ? _streamRequests[_selectedStreamRequest]
            : isStreaming ? draft?.Text ?? mockRequest : mockRequest;
        _streamResponses.Clear();
        _selectedStreamResponse = 0;
        StreamResponseEditor.Text = "";
        UpdateJsonAnnotations(RequestEditor, response: false);
        UpdateJsonAnnotations(StreamRequestEditor, response: false);
        StreamResponseCount.Text = "0 messages";
        StreamRequestHint.Text = bound.Method.ClientStreaming
            ? "Each tab is one message sent to the server"
            : "One request starts the response stream";
        StreamModeLabel.Text = bound.Method.ClientStreaming && bound.Method.ServerStreaming
            ? "Bidirectional"
            : bound.Method.ClientStreaming ? "Client streaming" : "Server streaming";
        ToolTip.SetTip(StreamModeLabel, bound.Method.ClientStreaming && bound.Method.ServerStreaming
            ? "Send messages individually in Interactive mode, or send all tabs as a batch."
            : bound.Method.ClientStreaming ? "All message tabs are sent as one client stream." : "One request starts a stream of responses.");
        AddStreamMessageButton.IsVisible = bound.Method.ClientStreaming;
        RenderStreamRequestTabs();
        RenderStreamResponseTabs();
        SetStatus(draft is null ? $"Request model generated · {bound.Method.Input}" : "Request draft restored", "SuccessBrush");
    }

    private void RestoreRequestDrafts(AppState state)
    {
        if (state.RequestDraft is { } previous) _requestDrafts[previous.Key] = previous;
        foreach (var draft in state.RequestDrafts ?? []) _requestDrafts[draft.Key] = draft;

        var selected = state.SelectedMethod ?? state.RequestDraft?.Key;
        if (selected is null) return;
        var document = _documents.FirstOrDefault(selected.MatchesDocument);
        var method = document?.Methods.FirstOrDefault(item => item.Service == selected.Service && item.Name == selected.Method);
        if (document is not null && method is not null)
            SelectMethod(new BoundMethod(document, method), _requestDrafts.GetValueOrDefault(selected));
    }

    private MethodKey? SaveCurrentRequestDraft()
    {
        if (_selectedDocument is not { } document || _selectedMethod is not { } method) return null;
        SaveCurrentStreamRequest();
        var draft = new SavedRequestDraft(document.SourcePath, document.Name, document.Package, method.Service, method.Name,
            method.ClientStreaming ? null : (method.ServerStreaming ? StreamRequestEditor.Text : RequestEditor.Text) ?? "",
            method.ClientStreaming ? [.. _streamRequests] : null, _selectedStreamRequest);
        var key = draft.Key;
        _requestDrafts[key] = draft;
        return key;
    }

    private void FormatRequest_Click(object? sender, RoutedEventArgs e)
    {
        var editor = sender == FormatStreamRequestButton ? StreamRequestEditor : RequestEditor;
        var source = editor.Text ?? "";
        try
        {
            var formatted = FormatJson(source);
            if (source != formatted)
            {
                editor.SelectAll();
                editor.SelectedText = formatted;
                editor.CaretIndex = 0;
            }
            SetStatus("Request JSON formatted", "SuccessBrush");
        }
        catch (JsonException ex)
        {
            SetStatus($"Invalid JSON on line {ex.LineNumber + 1}: {ex.Message}", "ErrorBrush");
        }
        editor.Focus();
    }

    // Keep token spelling intact, including escaped strings, duplicate keys and numeric precision.
    [GeneratedRegex(""" "(?:\\.|[^"\\])*" | [{}\[\],:] | [^\s{}\[\],:"]+ """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex JsonTokens();

    private static string FormatJson(string source)
    {
        using var document = JsonDocument.Parse(source);
        var result = new StringBuilder(source.Length);
        int depth = 0;
        char previous = '\0';
        foreach (var token in JsonTokens().EnumerateMatches(source))
        {
            char current = source[token.Index];
            bool closing = current is '}' or ']';
            bool afterOpening = previous is '{' or '[';
            if (closing) depth--;
            if (previous == ',' || (afterOpening && !closing) || (closing && !afterOpening))
                result.AppendLine().Append(' ', depth * 2);
            else if (previous == ':')
                result.Append(' ');
            result.Append(source, token.Index, token.Length);
            if (current is '{' or '[') depth++;
            previous = current;
        }
        return result.ToString();
    }

    private void StreamRequestEditor_TextChanged(object? sender, TextChangedEventArgs e)
    {
        SaveCurrentStreamRequest();
        if (_selectedMethod is { ClientStreaming: true } or { ServerStreaming: true }) ScheduleStateSave();
    }

    private void SaveCurrentStreamRequest()
    {
        if (_selectedMethod?.ClientStreaming == true && _selectedStreamRequest < _streamRequests.Count)
            _streamRequests[_selectedStreamRequest] = StreamRequestEditor.Text ?? "";
    }

    private void InteractiveStreamMode_Changed(object? sender, RoutedEventArgs e)
    {
        if (_selectedMethod is not { ClientStreaming: true, ServerStreaming: true }) return;
        SendStreamMessageButton.IsVisible = InteractiveStreamCheckBox.IsChecked == true;
        UpdateCallButtonContent(isStreaming: true);
    }

    private void UpdateCallButtonContent(bool isStreaming)
    {
        if (!isStreaming)
        {
            CallButton.Content = _callButtonDefaultContent;
            return;
        }

        var streamOpen = _activeDuplexSession is not null;
        var interactive = _selectedMethod is { ClientStreaming: true, ServerStreaming: true }
            && InteractiveStreamCheckBox.IsChecked == true;
        if (!streamOpen && !interactive)
        {
            CallButton.Content = "Start stream";
            return;
        }

        CallButton.Content = new StackPanel
        {
            Classes = { "inline" },
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = streamOpen ? "■" : "▶" },
                new TextBlock { Text = streamOpen ? "Finish stream" : "Open stream" }
            }
        };
    }

    private async void SendStreamMessage_Click(object? sender, RoutedEventArgs e)
    {
        if (_activeDuplexSession is null || _selectedDocument is null || _selectedMethod is null) return;
        if (!_selectedDocument.Messages.TryGetValue(_selectedMethod.Input, out var input)) return;
        try
        {
            var payload = EncodeStreamRequest(StreamRequestEditor.Text, input, _selectedDocument.Messages, _selectedDocument.Enums);
            SendStreamMessageButton.IsEnabled = false;
            await _activeDuplexSession.SendAsync(payload);
            SetStatus($"Sent stream message {_selectedStreamRequest + 1}", "InfoBrush");
        }
        catch (Exception ex)
        {
            StreamResponseEditor.Text = ex is RpcException rpc
                ? $"gRPC status {(int)rpc.StatusCode} ({rpc.StatusCode}): {rpc.Status.Detail}"
                : ex.Message;
            StreamResponseHint.Text = "Stream send failed";
            SetStatus(StreamResponseEditor.Text, "ErrorBrush");
        }
        finally { SendStreamMessageButton.IsEnabled = _activeDuplexSession is not null; }
    }

    private void AddStreamMessage_Click(object? sender, RoutedEventArgs e)
    {
        if (_selectedDocument is null || _selectedMethod?.ClientStreaming != true) return;
        SaveCurrentStreamRequest();
        _streamRequests.Add(JsonSerializer.Serialize(
            CreateMock(_selectedDocument, _selectedMethod.Input, new HashSet<string>(), _streamRequests.Count + 1), StateJsonOptions));
        _selectedStreamRequest = _streamRequests.Count - 1;
        RenderStreamRequestTabs();
        StreamRequestEditor.Text = _streamRequests[_selectedStreamRequest];
        ScheduleStateSave();
    }

    private void RemoveStreamMessage_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: int index } || _streamRequests.Count <= 1 || index < 0 || index >= _streamRequests.Count) return;
        SaveCurrentStreamRequest();
        _streamRequests.RemoveAt(index);
        _selectedStreamRequest = Math.Clamp(_selectedStreamRequest > index ? _selectedStreamRequest - 1 : _selectedStreamRequest, 0, _streamRequests.Count - 1);
        RenderStreamRequestTabs();
        StreamRequestEditor.Text = _streamRequests[_selectedStreamRequest];
        ScheduleStateSave();
    }

    private void SelectStreamRequest_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: int index } || index < 0 || index >= _streamRequests.Count) return;
        SaveCurrentStreamRequest();
        _selectedStreamRequest = index;
        RenderStreamRequestTabs();
        StreamRequestEditor.Text = _streamRequests[index];
        ScheduleStateSave();
    }

    private void RenderStreamRequestTabs()
    {
        StreamRequestTabs.Children.Clear();
        for (var index = 0; index < _streamRequests.Count; index++)
        {
            var tab = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 2 };
            var select = new Button
            {
                Content = $"Stream {index + 1}", Tag = index, Padding = new Avalonia.Thickness(9, 4),
                [!Button.ForegroundProperty] = new DynamicResourceExtension(index == _selectedStreamRequest ? "TextOnAccentBrush" : "ControlTextBrush"),
                [!Button.BackgroundProperty] = new DynamicResourceExtension(index == _selectedStreamRequest ? "SelectionBrush" : "PanelBrush"),
                BorderThickness = new Avalonia.Thickness(0), FontSize = 11
            };
            select.Click += SelectStreamRequest_Click;
            tab.Children.Add(select);
            if (_streamRequests.Count > 1)
            {
                var remove = new Button { Content = "×", Tag = index, Padding = new Avalonia.Thickness(6, 3), [!Button.BackgroundProperty] = new DynamicResourceExtension("PanelBrush"), BorderThickness = new Avalonia.Thickness(0), [!Button.ForegroundProperty] = new DynamicResourceExtension("SecondaryTextBrush") };
                remove.Click += RemoveStreamMessage_Click;
                tab.Children.Add(remove);
            }
            StreamRequestTabs.Children.Add(tab);
        }
    }

    private void RenderStreamResponseTabs()
    {
        StreamResponseTabs.Children.Clear();
        for (var index = 0; index < _streamResponses.Count; index++)
        {
            var label = _selectedMethod?.ClientStreaming == true && _selectedMethod.ServerStreaming == false
                ? "Response" : $"Stream {index + 1}";
            var button = new Button
            {
                Content = label, Tag = index, Padding = new Avalonia.Thickness(9, 4),
                [!Button.ForegroundProperty] = new DynamicResourceExtension(index == _selectedStreamResponse ? "TextOnAccentBrush" : "ControlTextBrush"),
                [!Button.BackgroundProperty] = new DynamicResourceExtension(index == _selectedStreamResponse ? "SelectionBrush" : "PanelBrush"),
                BorderThickness = new Avalonia.Thickness(0), FontSize = 11
            };
            button.Click += SelectStreamResponse_Click;
            StreamResponseTabs.Children.Add(button);
        }
        StreamResponseCount.Text = $"{_streamResponses.Count} {(_streamResponses.Count == 1 ? "message" : "messages")}";
    }

    private void SelectStreamResponse_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: int index } || index < 0 || index >= _streamResponses.Count) return;
        _selectedStreamResponse = index;
        StreamResponseEditor.Text = _streamResponses[index];
        RenderStreamResponseTabs();
    }

    private async Task AppendStreamResponseAsync(byte[] protobufResponse, ProtoMessage output,
        IReadOnlyDictionary<string, ProtoMessage> messages, IReadOnlyDictionary<string, ProtoEnum> enums)
    {
        var responseJson = JsonSerializer.Serialize(GrpcWireCodec.Decode(protobufResponse, output, messages, enums), StateJsonOptions);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _streamResponses.Add(responseJson);
            _selectedStreamResponse = _streamResponses.Count - 1;
            StreamResponseEditor.Text = responseJson;
            StreamResponseHint.Text = $"Received response {_streamResponses.Count}";
            RenderStreamResponseTabs();
        });
    }

    private object? CreateMock(ProtoDocument document, string type, HashSet<string> path, int variant = 0)
    {
        type = type.TrimStart('.');
        if (type == "google.protobuf.Timestamp")
            return new Dictionary<string, object?> { ["seconds"] = variant == 0 ? 1 : variant, ["nanos"] = 0 };
        if (type == "google.protobuf.Duration") return variant == 2 ? "2.5s" : "1.25s";
        if (type == "google.protobuf.Any")
        {
            var payloadType = string.IsNullOrEmpty(document.Package) ? "AnyPayload" : document.Package + ".AnyPayload";
            var any = new Dictionary<string, object?>();
            if (!document.Messages.ContainsKey(payloadType)) payloadType = "google.protobuf.StringValue";
            any["@type"] = $"type.googleapis.com/{payloadType}";
            var payload = payloadType == "google.protobuf.StringValue"
                ? new Dictionary<string, object?> { ["value"] = "example" }
                : (Dictionary<string, object?>)CreateMock(document, payloadType, path, variant)!;
            if (payloadType == "google.protobuf.StringValue") any["value"] = payload["value"];
            else foreach (var item in payload) any[item.Key] = item.Value;
            return any;
        }
        if (type == "google.protobuf.Struct") return new Dictionary<string, object?>
        {
            ["message"] = variant == 2 ? "example2" : "example1",
            ["enabled"] = true,
            ["items"] = new object?[] { "first", 2 }
        };
        if (type == "google.protobuf.Value") return "example";
        if (type == "google.protobuf.ListValue") return new object?[] { "example1", 2, true };
        if (GrpcWireCodec.TryGetWrapperValueType(type, out var wrapperValueType))
        {
            var mock = MockScalar(wrapperValueType, variant);
            return wrapperValueType is "int64" or "uint64" ? Convert.ToString(mock, CultureInfo.InvariantCulture)! : mock;
        }
        if (document.Enums.TryGetValue(type, out var protoEnum))
        {
            var values = protoEnum.Values.OrderBy(x => x.Key).Where(x => x.Key != 0).ToArray();
            if (values.Length == 0) values = protoEnum.Values.OrderBy(x => x.Key).ToArray();
            if (values.Length == 0) return 0;
            var index = variant <= 0 ? 0 : Math.Min(variant - 1, values.Length - 1);
            return values[index].Value;
        }
        if (path.Contains(type)) return new Dictionary<string, object?>();
        if (!document.Messages.TryGetValue(type, out var message)) return MockScalar(type, variant);
        path.Add(type);
        var result = new Dictionary<string, object?>();
        foreach (var field in message.Fields)
        {
            result[field.Name] = field.MapKeyType is { } mapKeyType
                ? new Dictionary<string, object?>
                {
                    [MockMapKey(mapKeyType, 1)] = CreateMock(document, field.Type, path, 1),
                    [MockMapKey(mapKeyType, 2)] = CreateMock(document, field.Type, path, 2)
                }
                : field.Repeated
                ? new[] { CreateMock(document, field.Type, path, 1), CreateMock(document, field.Type, path, 2) }
                : (type == "ErrorRequest" || type.EndsWith(".ErrorRequest", StringComparison.Ordinal)) && field.Name == "status_code"
                    ? "Unavailable"
                : (type == "ErrorRequest" || type.EndsWith(".ErrorRequest", StringComparison.Ordinal)) && field.Name == "message"
                    ? "Simulated error from the test service."
                : field.Name is "request_id" or "correlation_id"
                    ? Guid.NewGuid().ToString()
                    : CreateMock(document, field.Type, path, variant);
        }
        path.Remove(type);
        return result;
    }

    private static string MockMapKey(string keyType, int variant) => keyType.Split('.').Last() switch
    {
        "bool" => variant == 1 ? "true" : "false",
        "int32" or "sint32" or "sfixed32" or "uint32" or "fixed32" or
        "int64" or "sint64" or "sfixed64" or "uint64" or "fixed64" => variant.ToString(),
        _ => $"key{variant}"
    };

    private static object MockScalar(string type, int variant) => type switch
    {
        "string" => variant == 0 ? "example" : $"example{variant}",
        "bool" => variant != 2,
        "bytes" => variant == 2 ? "BAUG" : "AQID",
        "double" or "float" => variant == 0 ? 1.5 : variant + 0.5,
        "int32" or "sint32" or "sfixed32" or "uint32" or "fixed32" => variant == 0 ? 1 : variant,
        "int64" or "sint64" or "sfixed64" or "uint64" or "fixed64" => variant == 0 ? 1 : variant,
        _ => "example"
    };

    private async void Call_Click(object? sender, RoutedEventArgs e)
    {
        if (_activeDuplexSession is not null)
        {
            await FinishInteractiveStreamAsync();
            return;
        }
        if (_selectedMethod is null || _selectedDocument is null) { SetStatus("Select a method first", "WarningBrush"); return; }
        var isStreaming = _selectedMethod.ClientStreaming || _selectedMethod.ServerStreaming;

        CallButton.IsEnabled = false;
        var progressRing = new CircularProgressIndicator { Width = 18, Height = 18, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        var busyContent = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center
        };
        busyContent.Children.Add(progressRing);
        busyContent.Children.Add(new TextBlock { Text = isStreaming ? "Streaming..." : "Sending...", FontSize = 12, FontWeight = FontWeight.SemiBold, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
        CallButton.Content = busyContent;
        if (isStreaming)
        {
            _streamResponses.Clear();
            _selectedStreamResponse = 0;
            StreamResponseEditor.Text = "";
            StreamResponseHint.Text = "Waiting for stream responses...";
            RenderStreamResponseTabs();
        }
        else
        {
            ResponseEditor.Text = "";
            ResponseHint.Text = "· request in progress";
        }
        SetStatus($"Calling {_selectedMethod.Service}/{_selectedMethod.Name}…", "WarningBrush");
        var startedAt = Stopwatch.GetTimestamp();
        NormalizeAddressInput();
        var address = GetServerAddress();
        var certificate = UsesTls(address) ? _serverCertificate?.DataBase64 : null;
        try
        {
            if (string.IsNullOrWhiteSpace(AddressBox.Text))
                throw new InvalidDataException("Enter a server address, for example localhost:50051.");
            if (isStreaming) await CallStreamingAsync(startedAt, address, certificate);
            else
            {
                using var json = JsonDocument.Parse(RequestEditor.Text ?? "{}");
                var messages = _selectedDocument.Messages;
                if (!messages.TryGetValue(_selectedMethod.Input, out var input)) throw new InvalidDataException($"Request model {_selectedMethod.Input} was not found.");
                if (!messages.TryGetValue(_selectedMethod.Output, out var output)) throw new InvalidDataException($"Response model {_selectedMethod.Output} was not found.");
                var payload = GrpcWireCodec.Encode(json.RootElement, input, messages, _selectedDocument.Enums);
                var metadata = _metadata.Where(x => !string.IsNullOrWhiteSpace(x.Key))
                    .Select(x => new GrpcMetadata(x.Key, x.Value)).ToArray();
                var result = await GrpcTransport.CallAsync(address, _selectedDocument.Package, _selectedMethod, payload, output, messages, _selectedDocument.Enums, metadata, certificate);
                ResponseEditor.Text = JsonSerializer.Serialize(result.Response, StateJsonOptions);
                ResponseHint.Text = $"· gRPC {result.Status} · {result.Endpoint}";
                SetStatus($"Response received · {_selectedMethod.Service}/{_selectedMethod.Name} · {FormatCallDuration(startedAt)}", "SuccessBrush");
            }
        }
        catch (Exception ex)
        {
            var message = FormatCallError(ex, address);
            if (isStreaming)
            {
                StreamResponseEditor.Text = message;
                StreamResponseHint.Text = "Call failed";
            }
            else
            {
                ResponseEditor.Text = message;
                ResponseHint.Text = "· call failed";
            }
            SetStatus(ex is HttpRequestException ? $"Connection failed: {message}" : message, "ErrorBrush");
        }
        finally
        {
            progressRing.Stop();
            UpdateCallButtonContent(isStreaming);
            CallButton.IsEnabled = true;
            if (_activeDuplexSession is not null) SendStreamMessageButton.IsEnabled = true;
        }
    }

    private async Task FinishInteractiveStreamAsync()
    {
        var session = _activeDuplexSession;
        if (session is null) return;
        CallButton.IsEnabled = false;
        SendStreamMessageButton.IsEnabled = false;
        CallButton.Content = "Finishing...";
        try
        {
            await session.CompleteAsync();
            StreamResponseHint.Text = $"Stream completed · {_streamResponses.Count} response(s)";
            SetStatus($"Streaming completed · {_selectedMethod?.Service}/{_selectedMethod?.Name} · {FormatCallDuration(_duplexStartedAt)}", "SuccessBrush");
        }
        catch (Exception ex)
        {
            var message = ex is RpcException rpc ? $"gRPC status {(int)rpc.StatusCode} ({rpc.StatusCode}): {rpc.Status.Detail}" : ex.Message;
            StreamResponseEditor.Text = message;
            StreamResponseHint.Text = "Stream failed";
            SetStatus(message, "ErrorBrush");
        }
        finally
        {
            session.Dispose();
            _activeDuplexSession = null;
            ServiceTree.IsEnabled = true;
            InteractiveStreamCheckBox.IsEnabled = true;
            SendStreamMessageButton.IsEnabled = false;
            UpdateCallButtonContent(isStreaming: true);
            CallButton.IsEnabled = true;
        }
    }

    private async Task CallStreamingAsync(long startedAt, string address, string? certificate)
    {
        if (_selectedDocument is null || _selectedMethod is null) return;
        var messages = _selectedDocument.Messages;
        if (!messages.TryGetValue(_selectedMethod.Input, out var input)) throw new InvalidDataException($"Request model {_selectedMethod.Input} was not found.");
        if (!messages.TryGetValue(_selectedMethod.Output, out var output)) throw new InvalidDataException($"Response model {_selectedMethod.Output} was not found.");
        var metadata = _metadata.Where(x => !string.IsNullOrWhiteSpace(x.Key)).Select(x => new GrpcMetadata(x.Key, x.Value)).ToArray();
        var package = _selectedDocument.Package;
        var method = _selectedMethod;
        var enums = _selectedDocument.Enums;

        if (method.ClientStreaming && method.ServerStreaming && InteractiveStreamCheckBox.IsChecked == true)
        {
            _activeDuplexSession = GrpcStreamingTransport.StartInteractiveDuplexStreaming(address, package, method, metadata, certificate,
                frame => AppendStreamResponseAsync(frame, output, messages, enums));
            _duplexStartedAt = startedAt;
            ServiceTree.IsEnabled = false;
            InteractiveStreamCheckBox.IsEnabled = false;
            SendStreamMessageButton.IsEnabled = true;
            StreamResponseHint.Text = "Stream is open · send messages or finish the stream";
            SetStatus($"Interactive stream open · {method.Service}/{method.Name}", "InfoBrush");
            return;
        }

        if (!method.ClientStreaming)
        {
            var request = EncodeStreamRequest(StreamRequestEditor.Text, input, messages, enums);
            await GrpcStreamingTransport.CallServerStreamingAsync(address, package, method, request, metadata, certificate,
                frame => AppendStreamResponseAsync(frame, output, messages, enums));
        }
        else
        {
            var requests = _streamRequests.Select(value => EncodeStreamRequest(value, input, messages, enums)).ToArray();
            if (!method.ServerStreaming)
            {
                var response = await GrpcStreamingTransport.CallClientStreamingAsync(address, package, method, requests, metadata, certificate);
                await AppendStreamResponseAsync(response, output, messages, enums);
            }
            else
            {
                await GrpcStreamingTransport.CallDuplexStreamingAsync(address, package, method, requests, metadata, certificate,
                    frame => AppendStreamResponseAsync(frame, output, messages, enums));
            }
        }
        SetStatus($"Streaming completed · {method.Service}/{method.Name} · {FormatCallDuration(startedAt)}", "SuccessBrush");
        StreamResponseHint.Text = $"Stream completed · {_streamResponses.Count} response(s)";
    }

    private static string FormatCallDuration(long startedAt)
    {
        var elapsed = Stopwatch.GetElapsedTime(startedAt);
        if (elapsed.TotalMilliseconds < 1) return "<1 ms";
        return elapsed.TotalSeconds < 1
            ? $"{(int)elapsed.TotalMilliseconds} ms"
            : $"{elapsed.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture)} s";
    }

    private static byte[] EncodeStreamRequest(string? jsonText, ProtoMessage input,
        IReadOnlyDictionary<string, ProtoMessage> messages, IReadOnlyDictionary<string, ProtoEnum> enums)
    {
        using var json = JsonDocument.Parse(string.IsNullOrWhiteSpace(jsonText) ? "{}" : jsonText);
        return GrpcWireCodec.Encode(json.RootElement, input, messages, enums);
    }

    private void AddressBox_TextChanged(object? sender, TextChangedEventArgs e)
    {
        NormalizeAddressInput();
        UpdateCertificateUi();
        ScheduleStateSave();
    }

    private static bool UsesTls(string? address) =>
        address?.TrimStart().StartsWith("https://", StringComparison.OrdinalIgnoreCase) == true;

    private void NormalizeAddressInput()
    {
        var address = AddressBox.Text?.Trim() ?? "";
        var tls = UsesTls(address);
        if (!tls && !address.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return;

        var authority = address[(tls ? "https://".Length : "http://".Length)..];
        var suffix = authority.IndexOfAny(['/', '?', '#']);
        if (suffix >= 0) authority = authority[..suffix];
        AddressBox.Text = authority[(authority.LastIndexOf('@') + 1)..];
        AddressTlsSwitch.IsChecked = tls;
    }

    private string GetServerAddress()
    {
        var scheme = AddressTlsSwitch.IsChecked == true ? "https://" : "http://";
        return scheme + AddressBox.Text?.Trim();
    }

    private void AddressTlsSwitch_Changed(object? sender, RoutedEventArgs e)
    {
        UpdateCertificateUi();
        ScheduleStateSave();
    }

    private static string FormatCallError(Exception error, string? address)
    {
        var rpc = error as RpcException;
        var message = rpc is null ? error.Message : $"gRPC status {(int)rpc.StatusCode} ({rpc.StatusCode}): {rpc.Status.Detail}";
        if (UsesTls(address) || string.IsNullOrWhiteSpace(address)) return message;

        for (var cause = rpc?.Status.DebugException ?? error; cause is not null; cause = cause.InnerException)
        {
            if (cause is HttpRequestException { HttpRequestError: HttpRequestError.InvalidResponse or HttpRequestError.HttpProtocolError }
                or HttpIOException { HttpRequestError: HttpRequestError.InvalidResponse or HttpRequestError.HttpProtocolError })
                return "HTTP/2 handshake failed. If the server requires TLS, switch the address mode to TLS.";
        }
        return message;
    }

    private void ScheduleStateSave()
    {
        if (_isClosed) return;
        _stateSaveCancellation?.Cancel();
        _stateSaveCancellation?.Dispose();
        _stateSaveCancellation = new CancellationTokenSource();
        _ = SaveStateAfterDelayAsync(_stateSaveCancellation.Token);
    }

    private async Task SaveStateAfterDelayAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(500, cancellationToken);
            await SaveStateAsync(cancellationToken);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { SetStatus($"Could not save workspace: {ex.Message}", "ErrorBrush"); }
    }

    private void SaveStateOnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (e.Cancel) return;
        _stateSaveCancellation?.Cancel();
        _stateSaveCancellation?.Dispose();
        _stateSaveCancellation = null;
        try { SaveStateAsync().GetAwaiter().GetResult(); }
        catch (Exception ex) { Debug.WriteLine($"Could not save workspace on closing: {ex.Message}"); }
    }

    private Task SaveStateAsync(CancellationToken cancellationToken = default)
    {
        CaptureEditorSplits();
        var selectedMethod = SaveCurrentRequestDraft();
        var state = new AppState
        {
            Address = GetServerAddress(),
            Theme = _isLightTheme ? "Light" : "Dark",
            StackEditors = _stackEditors,
            EditorSplits = _editorSplits,
            SelectedMethod = selectedMethod,
            RequestDrafts = _requestDrafts.Values.ToList(),
            Protos = _documents.Select(ToSavedProto).ToList(),
            Metadata = _metadata.ToList(),
            ServerCertificate = _serverCertificate
        };
        return WriteStateAsync(JsonSerializer.Serialize(state, StateJsonOptions), cancellationToken);
    }

    private async Task WriteStateAsync(string json, CancellationToken cancellationToken)
    {
        await _saveLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        var temporaryPath = _statePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
            await File.WriteAllTextAsync(temporaryPath, json, cancellationToken).ConfigureAwait(false);
            File.Move(temporaryPath, _statePath, true);
        }
        finally
        {
            try
            {
                if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
            }
            finally { _saveLock.Release(); }
        }
    }

    private void SetStatus(string text, string brushKey)
    {
        StatusText.Text = text;
        StatusDot[!Avalonia.Controls.Shapes.Shape.FillProperty] = new DynamicResourceExtension(brushKey);
    }

    private sealed record ProtoDocument(string Name, string? SourcePath, string Content, string Package,
        Dictionary<string, ProtoMessage> Messages, Dictionary<string, ProtoEnum> Enums, List<ServiceMethod> Methods,
        Dictionary<string, string> Imports);
    private sealed record BoundMethod(ProtoDocument Document, ServiceMethod Method);
    private sealed record MethodKey(string? SourcePath, string? FileName, string Package, string Service, string Method)
    {
        private static string? NormalizePath(string? path) => OperatingSystem.IsWindows() ? path?.ToUpperInvariant() : path;

        public static MethodKey Create(string? sourcePath, string fileName, string package, string service, string method) =>
            new(NormalizePath(sourcePath), sourcePath is null ? fileName : null, package, service, method);

        public bool MatchesFile(ProtoDocument document) =>
            SourcePath == NormalizePath(document.SourcePath) && (SourcePath is not null || FileName == document.Name);

        public bool MatchesDocument(ProtoDocument document) => Package == document.Package && MatchesFile(document);
    }

    private sealed record SavedRequestDraft(string? SourcePath, string FileName, string Package, string Service,
        string Method, string? Text, List<string>? StreamMessages, int StreamTab)
    {
        [JsonIgnore]
        public MethodKey Key => MethodKey.Create(SourcePath, FileName, Package, Service, Method);
    }
    private sealed class AppState
    {
        public AppState() { }
        public string Address { get; set; } = "localhost:50051";
        public string Theme { get; set; } = "Dark";
        public bool StackEditors { get; set; }
        public Dictionary<string, double>? EditorSplits { get; set; }
        public MethodKey? SelectedMethod { get; set; }
        public List<SavedRequestDraft>? RequestDrafts { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SavedRequestDraft? RequestDraft { get; set; }
        public List<SavedProto> Protos { get; set; } = [];
        public List<MetadataEntry> Metadata { get; set; } = [];
        public SavedCertificate? ServerCertificate { get; set; }
    }
    private sealed class SavedProto
    {
        public SavedProto() { }
        public string Name { get; set; } = "";
        public string? SourcePath { get; set; }
        public string Content { get; set; } = "";
        public Dictionary<string, string>? Imports { get; set; }
    }
    private sealed class MetadataEntry
    {
        public MetadataEntry() { }
        public string Key { get; set; } = "";
        public string Value { get; set; } = "";
    }
    private sealed class CircularProgressIndicator : Control
    {
        private readonly DispatcherTimer _timer;
        private int _phase;

        public CircularProgressIndicator()
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(70) };
            _timer.Tick += (_, _) => { _phase = (_phase + 1) % 12; InvalidateVisual(); };
            _timer.Start();
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            var size = Math.Min(Bounds.Width, Bounds.Height);
            var centerX = Bounds.Width / 2;
            var centerY = Bounds.Height / 2;
            var radius = size * 0.35;
            var dotRadius = size * 0.075;
            for (var i = 0; i < 12; i++)
            {
                var angle = (i * 30 - _phase * 30 - 90) * Math.PI / 180;
                var x = centerX + Math.Cos(angle) * radius;
                var y = centerY + Math.Sin(angle) * radius;
                var tail = (i - _phase + 12) % 12;
                var alpha = (byte)(255 - tail * 17);
                var brush = new SolidColorBrush(Color.FromArgb(alpha, 255, 255, 255));
                context.DrawEllipse(brush, null, new Avalonia.Rect(x - dotRadius, y - dotRadius, dotRadius * 2, dotRadius * 2));
            }
        }

        public void Stop() => _timer.Stop();
    }
    private sealed class SavedCertificate
    {
        public SavedCertificate() { }
        public string Name { get; set; } = "";
        public string DataBase64 { get; set; } = "";
        [JsonIgnore]
        public string Details { get; set; } = "";
    }

    private const string SampleProto = """
        syntax = "proto3";
        package demo;
        message User { string id = 1; string name = 2; string email = 3; bool active = 4; }
        message GetUserRequest { string user_id = 1; }
        message GetUserResponse { User user = 1; }
        message SearchUsersRequest { string query = 1; int32 limit = 2; repeated string tags = 3; }
        message SearchUsersResponse { repeated User users = 1; int32 total = 2; }
        service UserService {
          rpc GetUser (GetUserRequest) returns (GetUserResponse);
          rpc SearchUsers (SearchUsersRequest) returns (SearchUsersResponse);
        }
        """;

}
