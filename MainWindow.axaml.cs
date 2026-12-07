using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;

namespace GrpcTester;

public partial class MainWindow : Window
{
    private static readonly JsonSerializerOptions StateJsonOptions = new() { WriteIndented = true };
    private readonly List<ProtoDocument> _documents = [];
    private readonly List<MetadataEntry> _metadata = [];
    private readonly string _statePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GrpcTester", "settings.json");
    private readonly SemaphoreSlim _saveLock = new(1, 1);
    private ProtoDocument? _selectedDocument;
    private ServiceMethod? _selectedMethod;
    private CancellationTokenSource? _addressSaveCancellation;
    private object? _callButtonDefaultContent;

    public MainWindow()
    {
        InitializeComponent();
        _callButtonDefaultContent = CallButton.Content;
        SetApplicationIcon();
        RestoreState();
        RenderMetadataRows();
        AddressBox.TextChanged += AddressBox_TextChanged;
        Closed += (_, _) => _addressSaveCancellation?.Cancel();
    }

    private void SetApplicationIcon()
    {
        const int size = 64;
        var artwork = new Canvas { Width = size, Height = size };
        artwork.Children.Add(new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new Avalonia.CornerRadius(15),
            Background = Brush("#111B31")
        });
        artwork.Children.Add(new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse("M18,18 L32,32 L46,18 M32,32 L32,47"),
            Stroke = Brush("#7DD3FC"),
            StrokeThickness = 5,
            Fill = Brushes.Transparent
        });
        AddIconNode(artwork, 18, 18, 18, "#EAF6FF", "#3B82F6");
        AddIconNode(artwork, 46, 18, 18, "#EAF6FF", "#3B82F6");
        AddIconNode(artwork, 32, 47, 18, "#EAF6FF", "#3B82F6");
        AddIconNode(artwork, 32, 32, 22, "#22D3EE", "#FFFFFF");

        artwork.Measure(new Avalonia.Size(size, size));
        artwork.Arrange(new Avalonia.Rect(0, 0, size, size));
        var bitmap = new RenderTargetBitmap(new Avalonia.PixelSize(size, size), new Avalonia.Vector(96, 96));
        bitmap.Render(artwork);
        BrandIcon.Source = bitmap;
        Icon = new WindowIcon(bitmap);
    }

    private static void AddIconNode(Canvas canvas, double centerX, double centerY, double diameter, string fill, string centerFill)
    {
        var outer = new Avalonia.Controls.Shapes.Ellipse { Width = diameter, Height = diameter, Fill = Brush(fill) };
        Canvas.SetLeft(outer, centerX - diameter / 2);
        Canvas.SetTop(outer, centerY - diameter / 2);
        canvas.Children.Add(outer);
        var innerDiameter = diameter * 0.39;
        var inner = new Avalonia.Controls.Shapes.Ellipse { Width = innerDiameter, Height = innerDiameter, Fill = Brush(centerFill) };
        Canvas.SetLeft(inner, centerX - innerDiameter / 2);
        Canvas.SetTop(inner, centerY - innerDiameter / 2);
        canvas.Children.Add(inner);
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
            AddressBox.Text = state.Address;
            _metadata.AddRange(state.Metadata ?? []);
            foreach (var saved in state.Protos)
            {
                try { _documents.Add(ParseProto(saved.Name, saved.SourcePath, saved.Content)); }
                catch { /* Skip a damaged proto file and keep the other saved entries available. */ }
            }
            RenderProtoTree();
            if (_documents.Count != state.Protos.Count)
                SetStatus("Некоторые сохранённые .proto не удалось прочитать", "#D29922");
        }
        catch (Exception ex)
        {
            AddressBox.Text = "localhost:50051";
            RenderProtoTree();
            SetStatus($"Не удалось загрузить локальные настройки: {ex.Message}", "#F85149");
        }
    }

    private async void LoadProto_Click(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Открыть Protocol Buffers файл",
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
            SetStatus($"Загружен {document.Name} · методов: {document.Methods.Count}", "#3FB950");
        }
        catch (Exception ex) { SetStatus($"Не удалось загрузить proto: {ex.Message}", "#F85149"); }
    }

    private ProtoDocument ParseProto(string name, string? sourcePath, string content)
    {
        var cleaned = Regex.Replace(content, @"//.*?$|/\*[\s\S]*?\*/", "", RegexOptions.Multiline);
        var package = Regex.Match(cleaned, @"\bpackage\s+([\w.]+)\s*;").Groups[1].Value;
        var messages = new Dictionary<string, ProtoMessage>(StringComparer.Ordinal);

        foreach (Match match in Regex.Matches(cleaned, @"message\s+(\w+)\s*\{([^{}]*)\}", RegexOptions.Singleline))
        {
            var fields = new List<ProtoField>();
            foreach (Match field in Regex.Matches(match.Groups[2].Value, @"(?:(repeated|optional)\s+)?([\w.]+)\s+(\w+)\s*=\s*(\d+)"))
                fields.Add(new(int.Parse(field.Groups[4].Value), field.Groups[3].Value, field.Groups[2].Value, field.Groups[1].Value == "repeated"));
            messages[match.Groups[1].Value] = new ProtoMessage(match.Groups[1].Value, fields);
        }
        messages["Timestamp"] = new ProtoMessage("Timestamp", [new(1, "seconds", "int64", false), new(2, "nanos", "int32", false)]);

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
        return new ProtoDocument(name, sourcePath, content, package, messages, methods);
    }

    private void RenderProtoTree()
    {
        ServiceTree.Items.Clear();
        foreach (var document in _documents)
        {
            var fileHeader = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8 };
            fileHeader.Children.Add(new TextBlock { Text = "▣", Foreground = Brush("#58A6FF"), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
            fileHeader.Children.Add(new TextBlock { Text = document.Name, FontSize = 12, FontWeight = FontWeight.SemiBold,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 165 });
            var remove = new Button { Content = "×", Tag = document, Padding = new Avalonia.Thickness(7, 2),
                Background = Brush("#10151C"), BorderThickness = new Avalonia.Thickness(0), Foreground = Brush("#8B949E"),
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
            ToolTip.SetTip(remove, "Удалить proto-файл");
            remove.Click += RemoveProto_Click;
            fileHeader.Children.Add(remove);

            var fileNode = new TreeViewItem { Header = fileHeader, IsExpanded = false, Tag = document };
            foreach (var group in document.Methods.GroupBy(x => x.Service))
            {
                var serviceHeader = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8 };
                serviceHeader.Children.Add(new Avalonia.Controls.Shapes.Path
                {
                    Data = Avalonia.Media.Geometry.Parse(ServiceIconGeometry),
                    Fill = Brush("#A371F7"),
                    Width = 16,
                    Height = 16,
                    Stretch = Avalonia.Media.Stretch.Uniform,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
                });
                serviceHeader.Children.Add(new TextBlock { Text = group.Key, FontSize = 12, FontWeight = FontWeight.SemiBold,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
                var serviceNode = new TreeViewItem { Header = serviceHeader, IsExpanded = false };
                foreach (var method in group)
                {
                    var methodHeader = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8 };
                    methodHeader.Children.Add(new TextBlock { Text = "↳", FontSize = 14, Foreground = Brush("#3FB950"),
                        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
                    methodHeader.Children.Add(new TextBlock { Text = method.Name, FontSize = 12, FontWeight = FontWeight.SemiBold,
                        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
                    var methodButton = new Button { Content = methodHeader, Tag = new BoundMethod(document, method),
                        HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                        Padding = new Avalonia.Thickness(6, 5), Background = Brush("#10151C"), BorderThickness = new Avalonia.Thickness(0),
                        FontSize = 12, FontWeight = FontWeight.SemiBold };
                    methodButton.Click += Method_Click;
                    serviceNode.Items.Add(new TreeViewItem { Header = methodButton, IsExpanded = false });
                }
                fileNode.Items.Add(serviceNode);
            }
            if (document.Methods.Count == 0)
                fileNode.Items.Add(new TreeViewItem { Header = new TextBlock { Text = "Сервисы не найдены", FontSize = 11, Foreground = Brush("#6E7681") }, IsExpanded = false });

            ServiceTree.Items.Add(fileNode);
        }
        if (_documents.Count == 0)
            ServiceTree.Items.Add(new TextBlock { Text = "Загрузите .proto файл, чтобы начать", FontSize = 11, Foreground = Brush("#6E7681"), Margin = new Avalonia.Thickness(5, 8) });
    }

    private void RenderMetadataRows()
    {
        MetadataRows.Children.Clear();
        MetadataCount.Text = _metadata.Count.ToString();
        foreach (var item in _metadata)
        {
            var row = new Grid { ColumnDefinitions = new Avalonia.Controls.ColumnDefinitions("1.1*,2*,Auto"), ColumnSpacing = 8 };
            var keyBox = new TextBox { Text = item.Key, Watermark = "key (например authorization)" };
            var valueBox = new TextBox { Text = item.Value, Watermark = "value" };
            Grid.SetColumn(valueBox, 1);
            keyBox.TextChanged += (_, _) => { item.Key = keyBox.Text ?? ""; ScheduleStateSave(); };
            valueBox.TextChanged += (_, _) => { item.Value = valueBox.Text ?? ""; ScheduleStateSave(); };
            var remove = new Button { Content = "×", Padding = new Avalonia.Thickness(9, 5), Foreground = Brush("#F85149"),
                Background = Brush("#161B22"), BorderThickness = new Avalonia.Thickness(0) };
            ToolTip.SetTip(remove, "Удалить metadata");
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

    private async void RemoveProto_Click(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { Tag: ProtoDocument document }) return;
        _documents.Remove(document);
        if (ReferenceEquals(_selectedDocument, document))
        {
            _selectedDocument = null;
            _selectedMethod = null;
            MethodTitle.Text = "Выберите метод";
            MethodSubtitle.Text = "Загрузите .proto файл, чтобы увидеть доступные сервисы";
            RequestEditor.Text = "";
            ResponseEditor.Text = "";
            ResponseHint.Text = "· результат вызова появится здесь";
        }
        RenderProtoTree();
        await SaveStateAsync();
        SetStatus($"Удалён {document.Name}", "#8B949E");
    }

    private void Method_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: BoundMethod bound }) return;
        _selectedDocument = bound.Document;
        _selectedMethod = bound.Method;
        MethodTitle.Text = bound.Method.Name;
        MethodSubtitle.Text = $"{bound.Document.Name}  /  {bound.Method.Service}.{bound.Method.Name}  ·  {bound.Method.Input} → {bound.Method.Output}";
        RequestEditor.Text = JsonSerializer.Serialize(CreateMock(bound.Document, bound.Method.Input, new HashSet<string>()), StateJsonOptions);
        ResponseEditor.Text = "";
        ResponseHint.Text = "· результат вызова появится здесь";
        SetStatus($"Модель запроса сгенерирована · {bound.Method.Input}", "#3FB950");
    }

    private object? CreateMock(ProtoDocument document, string type, HashSet<string> path)
    {
        type = type.TrimStart('.');
        if (type.EndsWith("Timestamp", StringComparison.Ordinal))
            return new Dictionary<string, object?> { ["seconds"] = 1, ["nanos"] = 0 };
        type = type.Split('.').Last();
        if (path.Contains(type)) return new Dictionary<string, object?>();
        if (!document.Messages.TryGetValue(type, out var message)) return MockScalar(type);
        path.Add(type);
        var result = new Dictionary<string, object?>();
        foreach (var field in message.Fields)
            result[field.Name] = field.Repeated
                ? new[] { CreateMock(document, field.Type, path), CreateMock(document, field.Type, path) }
                : CreateMock(document, field.Type, path);
        path.Remove(type);
        return result;
    }

    private static object MockScalar(string type) => type switch
    {
        "string" => "example", "bool" => true, "bytes" => "AQID", "double" or "float" => 1.5,
        "int32" or "sint32" or "sfixed32" or "uint32" or "fixed32" => 1,
        "int64" or "sint64" or "sfixed64" or "uint64" or "fixed64" => 1,
        _ => "example"
    };

    private async void Call_Click(object? sender, RoutedEventArgs e)
    {
        if (_selectedMethod is null || _selectedDocument is null) { SetStatus("Сначала выберите метод из списка", "#D29922"); return; }
        if (_selectedMethod.ClientStreaming || _selectedMethod.ServerStreaming)
        {
            SetStatus("Пока поддерживаются только unary методы (без stream)", "#D29922");
            return;
        }

        CallButton.IsEnabled = false;
        CallButton.Content = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            Children =
            {
                new ProgressBar { IsIndeterminate = true, Width = 28, Height = 5, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center },
                new TextBlock { Text = "Отправка…", FontSize = 12, FontWeight = FontWeight.SemiBold, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center }
            }
        };
        ResponseEditor.Text = "";
        ResponseHint.Text = "· выполняется запрос";
        SetStatus($"Вызов {_selectedMethod.Service}/{_selectedMethod.Name}…", "#D29922");
        try
        {
            using var json = JsonDocument.Parse(RequestEditor.Text ?? "{}");
            var messages = _selectedDocument.Messages;
            if (!messages.TryGetValue(_selectedMethod.Input, out var input)) throw new InvalidDataException($"Не найдена модель запроса {_selectedMethod.Input}.");
            if (!messages.TryGetValue(_selectedMethod.Output, out var output)) throw new InvalidDataException($"Не найдена модель ответа {_selectedMethod.Output}.");
            var payload = GrpcWireCodec.Encode(json.RootElement, input, messages);
            var metadata = _metadata.Where(x => !string.IsNullOrWhiteSpace(x.Key))
                .Select(x => new GrpcMetadata(x.Key, x.Value)).ToArray();
            var result = await GrpcTransport.CallAsync(AddressBox.Text ?? "", _selectedDocument.Package, _selectedMethod, payload, output, messages, metadata);
            ResponseEditor.Text = JsonSerializer.Serialize(result.Response, StateJsonOptions);
            ResponseHint.Text = $"· gRPC {result.Status} · {result.Endpoint}";
            SetStatus($"Ответ получен · {_selectedMethod.Service}/{_selectedMethod.Name}", "#3FB950");
        }
        catch (Exception ex)
        {
            ResponseEditor.Text = ex.Message;
            ResponseHint.Text = "· ошибка вызова";
            SetStatus(ex is HttpRequestException ? $"Не удалось подключиться: {ex.Message}" : ex.Message, "#F85149");
        }
        finally
        {
            CallButton.Content = _callButtonDefaultContent;
            CallButton.IsEnabled = true;
        }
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
        catch (Exception ex) { SetStatus($"Не удалось сохранить адрес: {ex.Message}", "#F85149"); }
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
                Protos = _documents.Select(x => new SavedProto { Name = x.Name, SourcePath = x.SourcePath, Content = x.Content }).ToList(),
                Metadata = _metadata.ToList()
            };
            var temporaryPath = _statePath + ".tmp";
            await File.WriteAllTextAsync(temporaryPath, JsonSerializer.Serialize(state, StateJsonOptions), cancellationToken);
            File.Move(temporaryPath, _statePath, true);
        }
        finally { _saveLock.Release(); }
    }

    private void SetStatus(string text, string color) { StatusText.Text = text; StatusDot.Fill = Brush(color); }
    private static IBrush Brush(string color) => new SolidColorBrush(Color.Parse(color));

    private sealed record ProtoDocument(string Name, string? SourcePath, string Content, string Package,
        Dictionary<string, ProtoMessage> Messages, List<ServiceMethod> Methods);
    private sealed record BoundMethod(ProtoDocument Document, ServiceMethod Method);
    private sealed class AppState
    {
        public AppState() { }
        public string Address { get; set; } = "localhost:50051";
        public List<SavedProto> Protos { get; set; } = [];
        public List<MetadataEntry> Metadata { get; set; } = [];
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

    private const string ServiceIconGeometry = "M5,0 H11 V3 H5 Z M7,3 H9 V6 H7 Z M0,5 H3 V11 H0 Z M3,7 H6 V9 H3 Z M6,5 H10 V11 H6 Z M10,7 H13 V9 H10 Z M13,5 H16 V11 H13 Z M7,10 H9 V13 H7 Z M5,13 H11 V16 H5 Z";
}
