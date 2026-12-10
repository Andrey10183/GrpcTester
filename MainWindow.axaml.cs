using System.Text.Json;
using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.Styling;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Grpc.Core;

namespace GrpcTester;

public partial class MainWindow : Window
{
    private static readonly JsonSerializerOptions StateJsonOptions = new() { WriteIndented = true };
    private readonly List<ProtoDocument> _documents = [];
    private readonly List<MetadataEntry> _metadata = [];
    private readonly List<string> _streamRequests = [];
    private readonly List<string> _streamResponses = [];
    private readonly string _statePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GrpcTester", "settings.json");
    private readonly SemaphoreSlim _saveLock = new(1, 1);
    private ProtoDocument? _selectedDocument;
    private ServiceMethod? _selectedMethod;
    private CancellationTokenSource? _addressSaveCancellation;
    private object? _callButtonDefaultContent;
    private SavedCertificate? _serverCertificate;
    private int _selectedStreamRequest;
    private int _selectedStreamResponse;
    private GrpcDuplexSession? _activeDuplexSession;
    private bool _isLightTheme;
    private Button? _previewOpener;
    private readonly string _applicationVersion = typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";

    public MainWindow()
    {
        InitializeComponent();
        Title = $"gRPC Tester v{_applicationVersion}";
        AboutVersion.Text = Title;
        _callButtonDefaultContent = CallButton.Content;
        RestoreState();
        ThemeSwitch.IsChecked = _isLightTheme;
        ThemeSwitch.IsCheckedChanged += ThemeSwitch_Changed;
        UpdateCertificateUi();
        RenderMetadataRows();
        AddressBox.TextChanged += AddressBox_TextChanged;
        StreamRequestEditor.TextChanged += StreamRequestEditor_TextChanged;
        Closed += (_, _) =>
        {
            _addressSaveCancellation?.Cancel();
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
            AddressBox.Text = state.Address;
            _metadata.AddRange(state.Metadata ?? []);
            if (state.ServerCertificate is not null)
            {
                try
                {
                    using var certificate = LoadCertificate(Convert.FromBase64String(state.ServerCertificate.DataBase64));
                    _serverCertificate = state.ServerCertificate;
                }
                catch { _serverCertificate = null; }
            }
            foreach (var saved in state.Protos)
            {
                try { _documents.Add(ParseProto(saved.Name, saved.SourcePath, saved.Content)); }
                catch { /* Skip a damaged proto file and keep the other saved entries available. */ }
            }
            RenderProtoTree();
            if (_documents.Count != state.Protos.Count)
                SetStatus("Some saved .proto files could not be read", "WarningBrush");
        }
        catch (Exception ex)
        {
            AddressBox.Text = "localhost:50051";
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
                DataBase64 = Convert.ToBase64String(certificate.RawData)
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
        CertificateButtonLabel.Text = _serverCertificate?.Name ?? "Add certificate";
        RemoveCertificateButton.IsVisible = _serverCertificate is not null;
        ToolTip.SetTip(CertificateButton, _serverCertificate is null
            ? "Add a root CA or self-signed server certificate"
            : $"Replace certificate: {_serverCertificate.Name}");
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

        try
        {
            var sourcePath = files[0].Path.LocalPath;
            var content = await File.ReadAllTextAsync(sourcePath);
            var document = ParseProto(files[0].Name, sourcePath, content);
            var existing = _documents.FindIndex(x => x.SourcePath is not null &&
                string.Equals(x.SourcePath, sourcePath, StringComparison.OrdinalIgnoreCase));
            if (existing >= 0) _documents[existing] = document;
            else _documents.Add(document);
            RenderProtoTree();
            await SaveStateAsync();
            SetStatus($"Loaded {document.Name} · methods: {document.Methods.Count}", "SuccessBrush");
        }
        catch (Exception ex) { SetStatus($"Could not load .proto file: {ex.Message}", "ErrorBrush"); }
    }

    private ProtoDocument ParseProto(string name, string? sourcePath, string content)
    {
        var cleaned = Regex.Replace(content, @"//.*?$|/\*[\s\S]*?\*/", "", RegexOptions.Multiline);
        var package = Regex.Match(cleaned, @"\bpackage\s+([\w.]+)\s*;").Groups[1].Value;
        var messages = new Dictionary<string, ProtoMessage>(StringComparer.Ordinal);
        var enums = new Dictionary<string, ProtoEnum>(StringComparer.Ordinal);

        foreach (Match enumMatch in Regex.Matches(cleaned, @"enum\s+(\w+)\s*\{([^{}]*)\}", RegexOptions.Singleline))
        {
            var values = new Dictionary<int, string>();
            foreach (Match value in Regex.Matches(enumMatch.Groups[2].Value, @"(\w+)\s*=\s*(-?\d+)\s*;"))
                values[int.Parse(value.Groups[2].Value)] = value.Groups[1].Value;
            enums[enumMatch.Groups[1].Value] = new ProtoEnum(enumMatch.Groups[1].Value, values);
        }

        foreach (var (messageName, messageBody) in ExtractProtoBlocks(cleaned, "message"))
        {
            var fields = new List<ProtoField>();
            foreach (Match map in Regex.Matches(messageBody, @"map\s*<\s*([\w.]+)\s*,\s*([\w.]+)\s*>\s*(\w+)\s*=\s*(\d+)\s*;"))
                fields.Add(new(int.Parse(map.Groups[4].Value), map.Groups[3].Value, map.Groups[2].Value, false,
                    MapKeyType: map.Groups[1].Value));

            var oneofByField = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (Match group in Regex.Matches(messageBody, @"oneof\s+(\w+)\s*\{([^{}]*)\}", RegexOptions.Singleline))
                foreach (Match field in Regex.Matches(group.Groups[2].Value, @"(?:(repeated|optional)\s+)?([\w.]+)\s+(\w+)\s*=\s*(\d+)"))
                    oneofByField[field.Groups[3].Value] = group.Groups[1].Value;

            var bodyWithoutMaps = Regex.Replace(messageBody, @"map\s*<\s*[\w.]+\s*,\s*[\w.]+\s*>\s*\w+\s*=\s*\d+\s*;", "");
            var bodyWithoutOneofBraces = Regex.Replace(bodyWithoutMaps, @"oneof\s+\w+\s*\{([^{}]*)\}", "$1", RegexOptions.Singleline);
            foreach (Match field in Regex.Matches(bodyWithoutOneofBraces, @"(?:(repeated|optional)\s+)?([\w.]+)\s+(\w+)\s*=\s*(\d+)"))
                fields.Add(new(int.Parse(field.Groups[4].Value), field.Groups[3].Value, field.Groups[2].Value,
                    field.Groups[1].Value == "repeated", oneofByField.GetValueOrDefault(field.Groups[3].Value),
                    field.Groups[1].Value == "optional"));
            fields.Sort((left, right) => left.Number.CompareTo(right.Number));
            messages[messageName] = new ProtoMessage(messageName, fields);
        }
        messages["Timestamp"] = new ProtoMessage("Timestamp", [new(1, "seconds", "int64", false), new(2, "nanos", "int32", false)]);
        messages.TryAdd("Duration", new ProtoMessage("Duration", [new(1, "seconds", "int64", false), new(2, "nanos", "int32", false)]));
        messages.TryAdd("Any", new ProtoMessage("Any", [new(1, "type_url", "string", false), new(2, "value", "bytes", false)]));
        messages.TryAdd("Struct", new ProtoMessage("Struct", [new(1, "fields", "Value", false, MapKeyType: "string")]));
        messages.TryAdd("Value", new ProtoMessage("Value", [
            new(1, "null_value", "NullValue", false, "kind"), new(2, "number_value", "double", false, "kind"),
            new(3, "string_value", "string", false, "kind"), new(4, "bool_value", "bool", false, "kind"),
            new(5, "struct_value", "Struct", false, "kind"), new(6, "list_value", "ListValue", false, "kind")]));
        messages.TryAdd("ListValue", new ProtoMessage("ListValue", [new(1, "values", "Value", true)]));
        foreach (var (wrapperName, wrapperType) in new Dictionary<string, string>
        {
            ["DoubleValue"] = "double", ["FloatValue"] = "float", ["Int64Value"] = "int64",
            ["UInt64Value"] = "uint64", ["Int32Value"] = "int32", ["UInt32Value"] = "uint32",
            ["BoolValue"] = "bool", ["StringValue"] = "string", ["BytesValue"] = "bytes"
        })
            messages.TryAdd(wrapperName, new ProtoMessage(wrapperName, [new(1, "value", wrapperType, false)]));
        enums.TryAdd("NullValue", new ProtoEnum("NullValue", new Dictionary<int, string> { [0] = "NULL_VALUE" }));

        var methods = new List<ServiceMethod>();
        foreach (Match serviceMatch in Regex.Matches(cleaned, @"service\s+(\w+)\s*\{([^{}]*)\}", RegexOptions.Singleline))
        {
            var service = serviceMatch.Groups[1].Value;
            foreach (Match method in Regex.Matches(serviceMatch.Groups[2].Value,
                @"rpc\s+(\w+)\s*\(\s*(stream\s+)?([\w.]+)\s*\)\s*returns\s*\(\s*(stream\s+)?([\w.]+)\s*\)"))
            {
                methods.Add(new(service, method.Groups[1].Value, method.Groups[3].Value.Split('.').Last(),
                    method.Groups[5].Value.Split('.').Last(), method.Groups[2].Success, method.Groups[4].Success));
            }
        }
        return new ProtoDocument(name, sourcePath, content, package, messages, enums, methods);
    }

    private static IEnumerable<(string Name, string Body)> ExtractProtoBlocks(string source, string keyword)
    {
        var declaration = new Regex($@"\b{Regex.Escape(keyword)}\s+(\w+)\s*\{{", RegexOptions.Singleline);
        var searchFrom = 0;
        while (searchFrom < source.Length)
        {
            var match = declaration.Match(source, searchFrom);
            if (!match.Success) yield break;
            var openingBrace = match.Index + match.Length - 1;
            var depth = 1;
            var cursor = openingBrace + 1;
            for (; cursor < source.Length && depth > 0; cursor++)
            {
                if (source[cursor] == '{') depth++;
                else if (source[cursor] == '}') depth--;
            }
            if (depth != 0) yield break;
            yield return (match.Groups[1].Value, source[(openingBrace + 1)..(cursor - 1)]);
            searchFrom = cursor;
        }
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
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 116 });
            var preview = new Button
            {
                Classes = { "fileAction" }, Tag = document,
                Content = new PathIcon { Width = 14, Height = 16, Data = Geometry.Parse(
                    "M3 1H12L17 6V21H3Z M5 3V19H15V8H10V3Z M12 4V6H14Z M7 11H13V12.5H7Z M7 15H13V16.5H7Z") }
            };
            ToolTip.SetTip(preview, "View .proto source");
            Avalonia.Automation.AutomationProperties.SetName(preview, $"View source of {document.Name}");
            preview.Click += PreviewProto_Click;
            fileHeader.Children.Add(preview);
            var remove = new Button { Classes = { "fileAction" }, Content = "×", Tag = document };
            ToolTip.SetTip(remove, "Remove .proto file");
            remove.Click += RemoveProto_Click;
            fileHeader.Children.Add(remove);

            var fileNode = new TreeViewItem { Header = fileHeader, IsExpanded = false, Tag = document };
            foreach (var group in document.Methods.GroupBy(x => x.Service))
            {
                var serviceHeader = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8 };
                serviceHeader.Children.Add(new TextBlock { Text = "▣", FontSize = 11, [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("ServiceBrush"),
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
                serviceHeader.Children.Add(new TextBlock { Text = group.Key, FontSize = 12, FontWeight = FontWeight.SemiBold,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
                var serviceNode = new TreeViewItem { Header = serviceHeader, IsExpanded = false };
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
        _previewOpener = button;
        ProtoPreviewTitle.Text = document.Name;
        ProtoSource.Inlines = ProtoSyntax.Highlight(document.Content);
        ProtoSourceScroll.Offset = default;
        ProtoPreview.IsVisible = true;
        ProtoSource.Focus();
    }

    private void CloseProtoPreview()
    {
        ProtoPreview.IsVisible = false;
        ProtoSource.ClearSelection();
        ProtoSource.Inlines?.Clear();
        _previewOpener?.Focus();
        _previewOpener = null;
    }

    private void CloseProtoPreview_Click(object? sender, RoutedEventArgs e) => CloseProtoPreview();

    private void ProtoPreview_KeyDown(object? sender, Avalonia.Input.KeyEventArgs e)
    {
        if (e.Key != Avalonia.Input.Key.Escape) return;
        e.Handled = true;
        CloseProtoPreview();
    }

    private async void RemoveProto_Click(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { Tag: ProtoDocument document }) return;
        _documents.Remove(document);
        if (ReferenceEquals(_selectedDocument, document) ||
            (document.SourcePath is not null && string.Equals(document.SourcePath, _selectedDocument?.SourcePath, StringComparison.OrdinalIgnoreCase)))
        {
            _selectedDocument = null;
            _selectedMethod = null;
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
        _selectedDocument = bound.Document;
        _selectedMethod = bound.Method;
        UpdateFileLabel();
        MethodTitle.Text = bound.Method.Name;
        MethodSubtitle.Text = $"{bound.Document.Name}  /  {bound.Method.Service}.{bound.Method.Name}  ·  {bound.Method.Input} → {bound.Method.Output}";
        var mockRequest = JsonSerializer.Serialize(CreateMock(bound.Document, bound.Method.Input, new HashSet<string>()), StateJsonOptions);
        RequestEditor.Text = mockRequest;
        RequestHint.Text = bound.Document.Messages.TryGetValue(bound.Method.Input, out var inputMessage)
            ? string.Join(" · ", new[]
            {
                inputMessage.Fields.Any(x => x.OneofGroup is not null) ? "all oneof options are generated; the last populated option is sent" : null,
                inputMessage.Fields.Any(x => x.Optional) ? "remove an optional field to leave it unset" : null
            }.Where(x => x is not null)) is { Length: > 0 } hint ? $"· {hint}" : "· edit values before sending"
            : "· edit values before sending";
        ResponseEditor.Text = "";
        ResponseHint.Text = "· response will appear here";
        var isStreaming = bound.Method.ClientStreaming || bound.Method.ServerStreaming;
        UnaryBody.IsVisible = !isStreaming;
        StreamingBody.IsVisible = isStreaming;
        var isDuplex = bound.Method.ClientStreaming && bound.Method.ServerStreaming;
        InteractiveStreamCheckBox.IsVisible = isDuplex;
        InteractiveStreamCheckBox.IsChecked = isDuplex;
        SendStreamMessageButton.IsVisible = isDuplex;
        SendStreamMessageButton.IsEnabled = false;
        SetStreamingButtonContent(isStreaming ? GetStreamingButtonLabel() : "");
        _streamRequests.Clear();
        if (bound.Method.ClientStreaming) _streamRequests.Add(mockRequest);
        _selectedStreamRequest = 0;
        StreamRequestEditor.Text = mockRequest;
        _streamResponses.Clear();
        _selectedStreamResponse = 0;
        StreamResponseEditor.Text = "";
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
        SetStatus($"Request model generated · {bound.Method.Input}", "SuccessBrush");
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
        if (_selectedMethod?.ClientStreaming == true && _selectedStreamRequest < _streamRequests.Count)
            _streamRequests[_selectedStreamRequest] = StreamRequestEditor.Text ?? "{}";
    }

    private void InteractiveStreamMode_Changed(object? sender, RoutedEventArgs e)
    {
        if (_selectedMethod is not { ClientStreaming: true, ServerStreaming: true }) return;
        SendStreamMessageButton.IsVisible = InteractiveStreamCheckBox.IsChecked == true;
        CallButton.Content = new TextBlock { Text = GetStreamingButtonLabel(), FontWeight = FontWeight.SemiBold };
    }

    private string GetStreamingButtonLabel() => _activeDuplexSession is not null
        ? "Finish stream"
        : _selectedMethod is { ClientStreaming: true, ServerStreaming: true } && InteractiveStreamCheckBox.IsChecked == true
            ? "Open stream" : "Start stream";

    private void SetStreamingButtonContent(string label)
    {
        if (string.IsNullOrEmpty(label)) CallButton.Content = _callButtonDefaultContent;
        else CallButton.Content = new TextBlock { Text = label, FontWeight = FontWeight.SemiBold };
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
        _streamRequests.Add(JsonSerializer.Serialize(
            CreateMock(_selectedDocument, _selectedMethod.Input, new HashSet<string>(), _streamRequests.Count + 1), StateJsonOptions));
        _selectedStreamRequest = _streamRequests.Count - 1;
        RenderStreamRequestTabs();
        StreamRequestEditor.Text = _streamRequests[_selectedStreamRequest];
    }

    private void RemoveStreamMessage_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: int index } || _streamRequests.Count <= 1) return;
        _streamRequests.RemoveAt(index);
        _selectedStreamRequest = Math.Clamp(_selectedStreamRequest > index ? _selectedStreamRequest - 1 : _selectedStreamRequest, 0, _streamRequests.Count - 1);
        RenderStreamRequestTabs();
        StreamRequestEditor.Text = _streamRequests[_selectedStreamRequest];
    }

    private void SelectStreamRequest_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: int index } || index < 0 || index >= _streamRequests.Count) return;
        _selectedStreamRequest = index;
        RenderStreamRequestTabs();
        StreamRequestEditor.Text = _streamRequests[index];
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
        if (type.EndsWith("Timestamp", StringComparison.Ordinal))
            return new Dictionary<string, object?> { ["seconds"] = variant == 0 ? 1 : variant, ["nanos"] = 0 };
        type = type.Split('.').Last();
        if (type == "Duration") return variant == 2 ? "2.5s" : "1.25s";
        if (type == "Any")
        {
            var payloadType = document.Messages.ContainsKey("AnyPayload") ? "AnyPayload" : "StringValue";
            var payload = payloadType == "AnyPayload"
                ? (Dictionary<string, object?>)CreateMock(document, payloadType, path, variant)!
                : new Dictionary<string, object?> { ["value"] = "example" };
            var packagePrefix = payloadType == "AnyPayload" && !string.IsNullOrEmpty(document.Package) ? document.Package + "." :
                payloadType == "AnyPayload" ? "" : "google.protobuf.";
            var any = new Dictionary<string, object?> { ["@type"] = $"type.googleapis.com/{packagePrefix}{payloadType}" };
            if (payloadType == "StringValue") any["value"] = payload["value"];
            else foreach (var item in payload) any[item.Key] = item.Value;
            return any;
        }
        if (type == "Struct") return new Dictionary<string, object?>
        {
            ["message"] = variant == 2 ? "example2" : "example1",
            ["enabled"] = true,
            ["items"] = new object?[] { "first", 2 }
        };
        if (type == "Value") return "example";
        if (type == "ListValue") return new object?[] { "example1", 2, true };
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
                : type == "ErrorRequest" && field.Name == "status_code"
                    ? "Unavailable"
                : type == "ErrorRequest" && field.Name == "message"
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
        try
        {
            if (isStreaming) await CallStreamingAsync();
            else
            {
                using var json = JsonDocument.Parse(RequestEditor.Text ?? "{}");
                var messages = _selectedDocument.Messages;
                if (!messages.TryGetValue(_selectedMethod.Input, out var input)) throw new InvalidDataException($"Request model {_selectedMethod.Input} was not found.");
                if (!messages.TryGetValue(_selectedMethod.Output, out var output)) throw new InvalidDataException($"Response model {_selectedMethod.Output} was not found.");
                var payload = GrpcWireCodec.Encode(json.RootElement, input, messages, _selectedDocument.Enums);
                var metadata = _metadata.Where(x => !string.IsNullOrWhiteSpace(x.Key))
                    .Select(x => new GrpcMetadata(x.Key, x.Value)).ToArray();
                var result = await GrpcTransport.CallAsync(AddressBox.Text ?? "", _selectedDocument.Package, _selectedMethod, payload, output, messages, _selectedDocument.Enums, metadata, _serverCertificate?.DataBase64);
                ResponseEditor.Text = JsonSerializer.Serialize(result.Response, StateJsonOptions);
                ResponseHint.Text = $"· gRPC {result.Status} · {result.Endpoint}";
                SetStatus($"Response received · {_selectedMethod.Service}/{_selectedMethod.Name}", "SuccessBrush");
            }
        }
        catch (Exception ex)
        {
            var message = ex is RpcException rpc
                ? $"gRPC status {(int)rpc.StatusCode} ({rpc.StatusCode}): {rpc.Status.Detail}"
                : ex.Message;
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
            CallButton.Content = isStreaming ? new TextBlock { Text = GetStreamingButtonLabel(), FontWeight = FontWeight.SemiBold } : _callButtonDefaultContent;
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
        CallButton.Content = new TextBlock { Text = "Finishing...", FontWeight = FontWeight.SemiBold };
        try
        {
            await session.CompleteAsync();
            StreamResponseHint.Text = $"Stream completed · {_streamResponses.Count} response(s)";
            SetStatus($"Streaming completed · {_selectedMethod?.Service}/{_selectedMethod?.Name}", "SuccessBrush");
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
            CallButton.Content = new TextBlock { Text = GetStreamingButtonLabel(), FontWeight = FontWeight.SemiBold };
            CallButton.IsEnabled = true;
        }
    }

    private async Task CallStreamingAsync()
    {
        if (_selectedDocument is null || _selectedMethod is null) return;
        var messages = _selectedDocument.Messages;
        if (!messages.TryGetValue(_selectedMethod.Input, out var input)) throw new InvalidDataException($"Request model {_selectedMethod.Input} was not found.");
        if (!messages.TryGetValue(_selectedMethod.Output, out var output)) throw new InvalidDataException($"Response model {_selectedMethod.Output} was not found.");
        var metadata = _metadata.Where(x => !string.IsNullOrWhiteSpace(x.Key)).Select(x => new GrpcMetadata(x.Key, x.Value)).ToArray();
        var address = AddressBox.Text ?? "";
        var package = _selectedDocument.Package;
        var method = _selectedMethod;
        var certificate = _serverCertificate?.DataBase64;
        var enums = _selectedDocument.Enums;

        if (method.ClientStreaming && method.ServerStreaming && InteractiveStreamCheckBox.IsChecked == true)
        {
            _activeDuplexSession = GrpcStreamingTransport.StartInteractiveDuplexStreaming(address, package, method, metadata, certificate,
                frame => AppendStreamResponseAsync(frame, output, messages, enums));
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
        SetStatus($"Streaming completed · {method.Service}/{method.Name}", "SuccessBrush");
        StreamResponseHint.Text = $"Stream completed · {_streamResponses.Count} response(s)";
    }

    private static byte[] EncodeStreamRequest(string? jsonText, ProtoMessage input,
        IReadOnlyDictionary<string, ProtoMessage> messages, IReadOnlyDictionary<string, ProtoEnum> enums)
    {
        using var json = JsonDocument.Parse(string.IsNullOrWhiteSpace(jsonText) ? "{}" : jsonText);
        return GrpcWireCodec.Encode(json.RootElement, input, messages, enums);
    }

    private void AddressBox_TextChanged(object? sender, TextChangedEventArgs e)
        => ScheduleStateSave();

    private void ScheduleStateSave()
    {
        _addressSaveCancellation?.Cancel();
        _addressSaveCancellation?.Dispose();
        _addressSaveCancellation = new CancellationTokenSource();
        var token = _addressSaveCancellation.Token;
        _ = SaveAddressAfterDelayAsync(token);
    }

    private async Task SaveAddressAfterDelayAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(500, cancellationToken);
            await SaveStateAsync(cancellationToken);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { SetStatus($"Could not save server address: {ex.Message}", "ErrorBrush"); }
    }

    private async Task SaveStateAsync(CancellationToken cancellationToken = default)
    {
        await _saveLock.WaitAsync(cancellationToken);
        try
        {
            var directory = Path.GetDirectoryName(_statePath)!;
            Directory.CreateDirectory(directory);
            var state = new AppState
            {
                Address = AddressBox.Text ?? "localhost:50051",
                Theme = _isLightTheme ? "Light" : "Dark",
                Protos = _documents.Select(x => new SavedProto { Name = x.Name, SourcePath = x.SourcePath, Content = x.Content }).ToList(),
                Metadata = _metadata.ToList(),
                ServerCertificate = _serverCertificate
            };
            var temporaryPath = _statePath + ".tmp";
            await File.WriteAllTextAsync(temporaryPath, JsonSerializer.Serialize(state, StateJsonOptions), cancellationToken);
            File.Move(temporaryPath, _statePath, true);
        }
        finally { _saveLock.Release(); }
    }

    private void SetStatus(string text, string brushKey)
    {
        StatusText.Text = text;
        StatusDot[!Avalonia.Controls.Shapes.Shape.FillProperty] = new DynamicResourceExtension(brushKey);
    }

    private sealed record ProtoDocument(string Name, string? SourcePath, string Content, string Package,
        Dictionary<string, ProtoMessage> Messages, Dictionary<string, ProtoEnum> Enums, List<ServiceMethod> Methods);
    private sealed record BoundMethod(ProtoDocument Document, ServiceMethod Method);
    private sealed class AppState
    {
        public AppState() { }
        public string Address { get; set; } = "localhost:50051";
        public string Theme { get; set; } = "Dark";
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
