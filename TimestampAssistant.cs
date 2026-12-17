using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using BadgeKind = GrpcTester.JsonFieldOverlay.BadgeKind;

namespace GrpcTester;

public partial class MainWindow
{
    private const string TimestampType = "google.protobuf.Timestamp";
    private static readonly CultureInfo TimestampCulture = CultureInfo.InvariantCulture;
    private sealed record JsonField(string Path, JsonNode Anchor, BadgeKind Kind, ProtoEnum? Enum = null,
        JsonObject? Parent = null, string? Property = null, string? SchemaName = null,
        IReadOnlyList<ProtoField>? Choices = null, ProtoField? Collection = null)
    {
        public JsonNode? Value => Parent is null ? Anchor : Property is null ? null : Parent[Property];
    }
    private sealed record BadgeCaption(string Text, string Path, BadgeKind Kind, string? Label = null, bool CanManage = false);
    private ContextMenu? _fieldMenu;

    private TextBox? _timestampEditor;
    private JsonObject? _timestampRoot;
    private string? _timestampSource;
    private JsonObject? _timestampValue;
    private bool _timestampUseLocal;
    private DateTimeOffset _timestampDisplayedInstant;

    private static bool HasRequestBadge(string type, ProtoDocument document, HashSet<string> visited) =>
        type is TimestampType or GrpcWireCodec.DurationType or GrpcWireCodec.AnyType or "bool" || IsBytesType(type) ||
        document.Enums.ContainsKey(type) ||
        (visited.Add(type) && document.Messages.TryGetValue(type, out var message)
            && message.Fields.Any(field => field.Repeated || field.MapKeyType is not null || field.OneofGroup is not null
                || HasRequestBadge(field.Type, document, visited)));

    private static string JsonPropertyName(JsonObject obj, string name)
    {
        var camel = GrpcWireCodec.RegexUnderscoreToCamel(name);
        return !obj.ContainsKey(name) && obj.ContainsKey(camel) ? camel : name;
    }

    private static IEnumerable<JsonField> FindAnnotatedFields(JsonNode? node, string type, string path,
        ProtoDocument document)
    {
        if (type == TimestampType && node is JsonObject timestamp)
        {
            yield return new(path, timestamp, BadgeKind.Timestamp);
            yield break;
        }
        if (type == GrpcWireCodec.DurationType && node is JsonValue duration)
        {
            yield return new(path, duration, BadgeKind.Duration);
            yield break;
        }
        if (IsBytesType(type) && node is JsonValue bytes && bytes.TryGetValue<string>(out _))
        {
            yield return new(path, bytes, BadgeKind.Bytes);
            yield break;
        }
        if (type == GrpcWireCodec.AnyType && node is JsonObject any)
        {
            yield return new(path, any, BadgeKind.Any);
            yield break;
        }
        if (node is JsonValue scalar && document.Enums.TryGetValue(type, out var definition))
        {
            yield return new(path, scalar, BadgeKind.Enum, definition);
            yield break;
        }
        if (type == "bool" && node is JsonValue boolean && boolean.TryGetValue<bool>(out _))
        {
            yield return new(path, boolean, BadgeKind.Boolean);
            yield break;
        }
        if (node is not JsonObject obj || !document.Messages.TryGetValue(type, out var message)) yield break;

        foreach (var group in message.Fields.Where(field => field.OneofGroup is not null).GroupBy(field => field.OneofGroup!))
        {
            var options = group.ToArray();
            var active = options.Select(field => JsonPropertyName(obj, field.Name)).LastOrDefault(property => obj[property] is not null);
            var anchor = active is null ? obj : obj[active] ?? obj;
            yield return new($"{path}.<{group.Key}>", anchor is JsonArray ? obj : anchor, BadgeKind.Oneof,
                Parent: obj, Property: active, SchemaName: group.Key, Choices: options);
        }

        foreach (var field in message.Fields)
        {
            var property = JsonPropertyName(obj, field.Name);
            var value = obj[property];
            var fieldPath = $"{path}.{property}";
            if (field is { Type: "bool", Optional: true })
                yield return new(fieldPath, value as JsonValue ?? (JsonNode)obj, BadgeKind.OptionalBoolean,
                    Parent: obj, Property: property, SchemaName: field.Name);
            else if (field.MapKeyType is not null)
            {
                if (value is null or JsonObject)
                    yield return new(fieldPath, value ?? obj, BadgeKind.Map, Parent: obj, Property: property, Collection: field);
                if (value is not JsonObject map) continue;
                foreach (var entry in map)
                    foreach (var found in FindAnnotatedFields(entry.Value, field.Type,
                                 $"{fieldPath}[{JsonSerializer.Serialize(entry.Key)}]", document))
                        yield return found;
            }
            else if (field.Repeated)
            {
                if (value is null or JsonArray)
                    yield return new(fieldPath, value ?? obj, BadgeKind.Repeated, Parent: obj, Property: property, Collection: field);
                if (value is not JsonArray array) continue;
                for (int i = 0; i < array.Count; i++)
                    foreach (var found in FindAnnotatedFields(array[i], field.Type, $"{fieldPath}[{i}]", document))
                        yield return found;
            }
            else
            {
                foreach (var found in FindAnnotatedFields(value, field.Type, fieldPath, document))
                    yield return found;
            }
        }
    }

    private static bool ReadTimestamp(JsonObject value, out DateTimeOffset date, out int nanos)
    {
        date = default;
        nanos = 0;
        if (!long.TryParse(value["seconds"]?.ToString() ?? "0", NumberStyles.AllowLeadingSign, TimestampCulture, out var seconds)
            || seconds is < -62135596800L or > 253402300799L
            || !int.TryParse(value["nanos"]?.ToString() ?? "0", NumberStyles.AllowLeadingSign, TimestampCulture, out nanos)
            || nanos is < 0 or > 999999999)
            return false;
        date = DateTimeOffset.FromUnixTimeSeconds(seconds);
        return true;
    }

    private static string FormatTimestampTime(DateTimeOffset date, int nanos) =>
        date.ToString("HH:mm:ss", TimestampCulture) + (nanos == 0 ? "" : "." + nanos.ToString("D9", TimestampCulture).TrimEnd('0'));

    private void JsonBadge_EditRequested(object? sender, JsonFieldOverlay.BadgeEdit edit)
    {
        if (sender is not JsonFieldOverlay { TemplatedParent: TextBox editor } overlay) return;
        if (edit.Annotation.Kind == BadgeKind.JsonPreview)
            OpenResponseJsonPreview(editor, edit.Annotation);
        else if (edit.Annotation.Kind == BadgeKind.Timestamp)
            OpenTimestamp(editor, edit.Annotation.Path);
        else if (edit.Annotation.Kind == BadgeKind.Duration)
            OpenDuration(editor, edit.Annotation);
        else if (edit.Annotation.Kind == BadgeKind.Bytes)
            OpenBytes(editor, edit.Annotation);
        else if (edit.Annotation.Kind == BadgeKind.Any)
            OpenAny(editor, edit.Annotation.Path);
        else if (edit.Annotation.Kind is BadgeKind.Repeated or BadgeKind.Map)
            EditCollection(editor, edit.Annotation, edit.ManageCollection);
        else if (overlay.TranslatePoint(edit.Bounds.TopLeft, editor) is { } position)
            EditJsonChoice(editor, edit.Annotation, new Rect(position, edit.Bounds.Size));
    }

    private void EditJsonChoice(TextBox editor, JsonFieldOverlay.Annotation annotation, Rect anchor)
    {
        if (_selectedDocument is not { } document || _selectedMethod is not { } method || editor.Text is not { } source) return;
        try
        {
            var root = JsonNode.Parse(source);
            var field = FindAnnotatedFields(root, method.Input, "$", document)
                .FirstOrDefault(candidate => candidate.Path == annotation.Path && candidate.Kind == annotation.Kind);
            if (field is null) return;

            if (field.Kind == BadgeKind.Boolean && field.Value is JsonValue scalar && scalar.TryGetValue<bool>(out var value))
            {
                ReplaceJsonLiteral(editor, annotation, value ? "false" : "true");
                return;
            }

            _fieldMenu?.Close();
            var menu = new ContextMenu { Placement = PlacementMode.Bottom, PlacementRect = anchor };
            void AddChoice(string title, bool selected, Action apply)
            {
                var item = new MenuItem { Header = title };
                if (selected) item.Icon = new TextBlock { Text = "✓" };
                item.Click += (_, _) =>
                {
                    if (editor.Text != source || !ReferenceEquals(_selectedMethod, method) || !ReferenceEquals(_selectedDocument, document)) return;
                    apply();
                    editor.Focus();
                };
                menu.Items.Add(item);
            }

            if (field.Enum is { } definition)
            {
                var current = field.Value?.ToString();
                foreach (var (name, number) in definition.Numbers)
                {
                    var selected = current == name || (current == number.ToString(CultureInfo.InvariantCulture) && definition.Values[number] == name);
                    AddChoice(name, selected, () =>
                    {
                        if (current != name) ReplaceJsonLiteral(editor, annotation, JsonSerializer.Serialize(name));
                    });
                }
            }
            else if (field is { Kind: BadgeKind.OptionalBoolean, Parent: { } parent, Property: { } property, SchemaName: { } schemaName })
            {
                var current = field.Value is JsonValue flag && flag.TryGetValue<bool>(out var state) ? state : (bool?)null;
                void Assign(bool next)
                {
                    if (current == next) return;
                    if (annotation.Length > 0) ReplaceJsonLiteral(editor, annotation, next ? "true" : "false");
                    else
                    {
                        parent[property] = JsonValue.Create(next);
                        ReplaceJsonRequest(editor, root!);
                    }
                }
                AddChoice("true", current == true, () => Assign(true));
                AddChoice("false", current == false, () => Assign(false));
                AddChoice("Unset", field.Value is null, () =>
                {
                    if (RemoveJsonProperty(parent, schemaName)) ReplaceJsonRequest(editor, root!);
                });
            }
            else if (field is { Kind: BadgeKind.Oneof, Parent: { } oneofParent, Choices: { } choices })
            {
                foreach (var choice in choices)
                {
                    var propertyName = JsonPropertyName(oneofParent, choice.Name);
                    AddChoice(choice.Name, field.Property == propertyName,
                        () => ApplyOneofChoice(editor, root!, oneofParent, choices, document, choice));
                }
                AddChoice("Unset", field.Property is null, () => ApplyOneofChoice(editor, root!, oneofParent, choices, document, null));
            }
            else return;

            menu.Closed += (_, _) => { if (ReferenceEquals(_fieldMenu, menu)) _fieldMenu = null; };
            _fieldMenu = menu;
            menu.Open(editor);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            SetStatus($"Could not edit JSON field: {ex.Message}", "ErrorBrush");
        }
    }

    private void ApplyOneofChoice(TextBox editor, JsonNode root, JsonObject parent, IReadOnlyList<ProtoField> choices,
        ProtoDocument document, ProtoField? selected)
    {
        var changed = false;
        if (selected is not null)
        {
            var property = JsonPropertyName(parent, selected.Name);
            if (parent[property] is null)
            {
                parent[property] = JsonSerializer.SerializeToNode(CreateMock(document, selected.Type, []), StateJsonOptions);
                changed = true;
            }
        }
        foreach (var choice in choices)
            if (choice != selected && RemoveJsonProperty(parent, choice.Name)) changed = true;
        if (changed) ReplaceJsonRequest(editor, root);
    }

    private static bool RemoveJsonProperty(JsonObject parent, string name)
    {
        var removed = parent.Remove(name);
        return parent.Remove(GrpcWireCodec.RegexUnderscoreToCamel(name)) || removed;
    }

    private static void ReplaceJsonLiteral(TextBox editor, JsonFieldOverlay.Annotation annotation, string literal)
    {
        editor.SelectionStart = annotation.Offset;
        editor.SelectionEnd = annotation.Offset + annotation.Length;
        editor.SelectedText = literal;
        editor.CaretIndex = annotation.Offset + literal.Length;
    }

    private static void ReplaceJsonRequest(TextBox editor, JsonNode root)
    {
        editor.SelectAll();
        editor.SelectedText = root.ToJsonString(StateJsonOptions);
        editor.CaretIndex = 0;
    }

    private void OpenTimestamp(TextBox editor, string path)
    {
        if (_selectedDocument is not { } document || _selectedMethod is not { } method) return;
        try
        {
            var root = JsonNode.Parse(editor.Text ?? "") as JsonObject;
            var field = FindAnnotatedFields(root, method.Input, "$", document)
                .FirstOrDefault(candidate => candidate.Path == path);
            if (field?.Value is not JsonObject timestamp || !ReadTimestamp(timestamp, out var date, out _)) return;
            _timestampEditor = editor;
            _timestampValue = timestamp;
            _timestampRoot = root;
            _timestampSource = editor.Text;
            TimestampPanel.IsVisible = true;
            if (!TryLoadTimestampFields(date, _timestampUseLocal))
                TryLoadTimestampFields(date, useLocal: false);
            TimestampDate.Focus();
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            SetStatus($"Could not open Timestamp assistant: {ex.Message}", "ErrorBrush");
        }
    }

    private bool TryLoadTimestampFields(DateTimeOffset instant, bool useLocal)
    {
        DateTimeOffset display;
        try
        {
            display = useLocal ? instant.ToOffset(TimeZoneInfo.Local.GetUtcOffset(instant)) : instant.ToUniversalTime();
        }
        catch (ArgumentException)
        {
            ShowTimestampError("This date is outside the range of the local time zone.");
            return false;
        }

        _timestampUseLocal = useLocal;
        _timestampDisplayedInstant = display.AddTicks(-(display.Ticks % TimeSpan.TicksPerSecond));
        TimestampZoneSwitch.IsChecked = useLocal;
        TimestampDate.SelectedDate = display.Date;
        TimestampHours.Value = display.Hour;
        TimestampMinutes.Value = display.Minute;
        TimestampSeconds.Value = display.Second;
        TimestampError.IsVisible = false;
        UpdateTimestampZoneDetails();
        return true;
    }

    private void TimestampNow_Click(object? sender, RoutedEventArgs e) =>
        TryLoadTimestampFields(DateTimeOffset.UtcNow, _timestampUseLocal);

    private void TimestampZone_Changed(object? sender, RoutedEventArgs e)
    {
        var useLocal = TimestampZoneSwitch.IsChecked == true;
        if (useLocal == _timestampUseLocal) return;
        if (!TryReadTimestampFields(out var instant) || !TryLoadTimestampFields(instant, useLocal))
            TimestampZoneSwitch.IsChecked = _timestampUseLocal;
    }

    private bool TryReadTimestampFields(out DateTimeOffset instant)
    {
        instant = default;
        if (!TryGetTimestampWallTime(out var wallTime))
        {
            ShowTimestampError("Choose a date and enter hours, minutes, and seconds.");
            return false;
        }

        var zone = _timestampUseLocal ? TimeZoneInfo.Local : TimeZoneInfo.Utc;
        if (TryResolveTimestamp(wallTime, zone, _timestampDisplayedInstant, out instant, out var error))
            return true;
        ShowTimestampError(error);
        return false;
    }

    private bool TryGetTimestampWallTime(out DateTime wallTime)
    {
        wallTime = default;
        if (TimestampDate.SelectedDate is not { } date
            || TimestampHours.Value is not { } hours
            || TimestampMinutes.Value is not { } minutes
            || TimestampSeconds.Value is not { } seconds)
            return false;

        wallTime = DateTime.SpecifyKind(date.Date + new TimeSpan((int)hours, (int)minutes, (int)seconds), DateTimeKind.Unspecified);
        return true;
    }

    private void UpdateTimestampZoneDetails()
    {
        TimestampZoneDetails.IsVisible = _timestampUseLocal;
        if (!_timestampUseLocal) return;

        var zone = TimeZoneInfo.Local;
        TimestampZoneName.Text = zone.Id;
        TimestampZoneOffset.Text = TryGetTimestampWallTime(out var wallTime)
            && TryResolveTimestamp(wallTime, zone, _timestampDisplayedInstant, out var instant, out _)
            ? instant.ToString("'UTC'zzz", TimestampCulture)
            : "—";
    }

    private static bool TryResolveTimestamp(DateTime wallTime, TimeZoneInfo zone, DateTimeOffset displayed,
        out DateTimeOffset instant, out string error)
    {
        instant = default;
        if (zone.IsInvalidTime(wallTime))
        {
            error = "This local time does not exist due to a clock change. Choose a different time.";
            return false;
        }

        var offset = zone.GetUtcOffset(wallTime);
        if (zone.IsAmbiguousTime(wallTime))
        {
            var offsets = zone.GetAmbiguousTimeOffsets(wallTime);
            offset = displayed.DateTime == wallTime && offsets.Contains(displayed.Offset) ? displayed.Offset : offsets.Max();
        }

        try { instant = new DateTimeOffset(wallTime, offset); }
        catch (ArgumentException)
        {
            error = "This date and time is outside the supported UTC range.";
            return false;
        }

        error = "";
        return true;
    }

    private void ShowTimestampError(string message)
    {
        TimestampError.Text = message;
        TimestampError.IsVisible = true;
    }

    private void InitializeTimestampInputs()
    {
        TimestampDate.AddHandler(PointerWheelChangedEvent, TimestampDate_Wheel, RoutingStrategies.Tunnel);
        TimestampDate.SelectedDateChanged += (_, _) => UpdateTimestampZoneDetails();
        foreach (var part in new[] { TimestampHours, TimestampMinutes, TimestampSeconds })
        {
            part.AddHandler(PointerWheelChangedEvent, TimestampTime_Wheel, RoutingStrategies.Tunnel);
            part.ValueChanged += (_, _) => UpdateTimestampZoneDetails();
        }
    }

    private void TimestampDate_Wheel(object? sender, PointerWheelEventArgs e)
    {
        if (TimestampDate.IsDropDownOpen || e.Delta.Y == 0) return;
        var today = _timestampUseLocal ? DateTime.Now : DateTime.UtcNow;
        var date = DateOnly.FromDateTime(TimestampDate.SelectedDate ?? today);
        var day = Math.Clamp(date.DayNumber + Math.Sign(e.Delta.Y), DateOnly.MinValue.DayNumber, DateOnly.MaxValue.DayNumber);
        TimestampDate.SelectedDate = DateOnly.FromDayNumber(day).ToDateTime(TimeOnly.MinValue);
        e.Handled = true;
    }

    private static void TimestampTime_Wheel(object? sender, PointerWheelEventArgs e)
    {
        if (sender is not NumericUpDown part || e.Delta.Y == 0) return;
        var value = (part.Value ?? part.Minimum) + Math.Sign(e.Delta.Y) * part.Increment;
        part.Value = Math.Clamp(value, part.Minimum, part.Maximum);
        e.Handled = true;
    }

    private void ApplyTimestamp_Click(object? sender, RoutedEventArgs e)
    {
        if (_timestampValue is not { } timestamp || _timestampEditor is not { } editor) return;
        if (!TryReadTimestampFields(out var instant)) return;
        if (editor.Text != _timestampSource)
        {
            CloseTimestampPanel();
            SetStatus("The request changed. Open the Timestamp assistant again.", "WarningBrush");
            return;
        }
        var selectedSeconds = instant.ToUnixTimeSeconds();
        if (ReadTimestamp(timestamp, out var existing, out _) && existing.ToUnixTimeSeconds() == selectedSeconds)
        {
            CloseTimestampPanel();
            return;
        }
        timestamp["seconds"] = selectedSeconds;
        timestamp["nanos"] = 0;
        var root = _timestampRoot!;
        CloseTimestampPanel();
        ReplaceJsonRequest(editor, root);
    }

    private void CancelTimestamp_Click(object? sender, RoutedEventArgs e) => CloseTimestampPanel();

    private void TimestampPanel_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        CloseTimestampPanel();
        e.Handled = true;
    }

    private void CloseTimestampPanel()
    {
        TimestampPanel.IsVisible = false;
        _timestampValue = null;
        _timestampEditor?.Focus();
        _timestampEditor = null;
        _timestampRoot = null;
        _timestampSource = null;
    }

    private void UpdateJsonAnnotations(TextBox editor, bool response)
    {
        JsonFieldOverlay.SetAnnotations(editor, null);
        if (editor.Text is not { Length: > 0 } json || _selectedDocument is not { } document || _selectedMethod is not { } method)
            return;
        var type = response ? method.Output : method.Input;
        if (!response && !HasRequestBadge(type, document, [])) return;

        try
        {
            var root = JsonNode.Parse(json);
            var captions = new Dictionary<JsonNode, List<BadgeCaption>>(ReferenceEqualityComparer.Instance);
            if (response) AddResponseCaptions(root, "$", captions);
            foreach (var field in FindAnnotatedFields(root, type, "$", document))
            {
                BadgeCaption caption;
                if (field.Kind == BadgeKind.Timestamp && field.Value is JsonObject timestamp && ReadTimestamp(timestamp, out var date, out var nanos))
                {
                    var text = $"{date.ToString("yyyy-MM-dd", TimestampCulture)} {FormatTimestampTime(date, nanos)} UTC";
                    caption = new(text, field.Path, BadgeKind.Timestamp, text);
                }
                else if (field.Kind == BadgeKind.Duration)
                {
                    if (TryReadDuration(field.Value, out var duration))
                    {
                        var text = FormatDurationCaption(duration);
                        caption = new(text, field.Path, BadgeKind.Duration, text);
                    }
                    else if (!response)
                        caption = new("Set duration", field.Path, BadgeKind.Duration, "Set duration");
                    else continue;
                }
                else if (field.Kind == BadgeKind.Bytes && field.Value is JsonValue literal && literal.TryGetValue<string>(out var encoded))
                {
                    if (TryDecodeBytes(encoded, BytesFormat.Base64, out var data))
                    {
                        var count = FormatByteCount(data.Length);
                        caption = new(response ? "View bytes" : "Edit bytes", field.Path, BadgeKind.Bytes, count);
                    }
                    else if (!response)
                        caption = new("Edit bytes", field.Path, BadgeKind.Bytes, "Invalid Base64");
                    else continue;
                }
                else if (field.Kind == BadgeKind.Any && field.Value is JsonObject any)
                {
                    var anyType = ReadAnyType(any);
                    var label = anyType is null ? "Choose Any type" : $"Any · {anyType[(anyType.LastIndexOf('.') + 1)..]}";
                    caption = new(anyType ?? label, field.Path, BadgeKind.Any, label);
                }
                else if (response)
                {
                    if (field.Kind != BadgeKind.Map || field.Value is not JsonObject map) continue;
                    caption = CollectionCountCaption(field.Path, map.Count, "entry", "entries");
                }
                else if (field.Kind == BadgeKind.Enum) caption = new("Choose enum value", field.Path, BadgeKind.Enum);
                else if (field.Kind == BadgeKind.Boolean) caption = new("Toggle true or false", field.Path, BadgeKind.Boolean, "Toggle");
                else if (field.Kind == BadgeKind.OptionalBoolean)
                {
                    var label = field.Value is null ? $"{field.Property} (unset)" :
                        ReferenceEquals(field.Anchor, field.Parent) ? field.Property : null;
                    caption = new("Choose true, false, or unset", field.Path, BadgeKind.OptionalBoolean, label);
                }
                else if (field.Kind == BadgeKind.Oneof)
                    caption = new($"Choose a variant for {field.SchemaName}", field.Path, BadgeKind.Oneof,
                        $"{field.SchemaName}: {field.Property ?? "unset"}");
                else if (field.Kind is BadgeKind.Repeated or BadgeKind.Map)
                {
                    var action = field.Kind == BadgeKind.Map ? "+ Entry" : "+ Item";
                    var value = field.Value;
                    var count = value switch
                    {
                        JsonArray items => items.Count,
                        JsonObject entries => entries.Count,
                        _ => 0
                    };
                    var label = $"{action} · {count}";
                    if (value is null) label += $" · {field.Property}";
                    var tip = count == 0 ? $"Add to {field.Path}" : $"Add to {field.Path} · use the arrow to edit or remove";
                    caption = new(tip, field.Path, field.Kind, label, CanManage: count > 0);
                }
                else continue;

                AddBadgeCaption(captions, field.Anchor, caption);
            }
            if (captions.Count == 0) return;
            JsonFieldOverlay.SetAnnotations(editor, LocateBadges(json, root, captions));

        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            // JSON can be incomplete during editing, or the response can contain a transport error.
        }
    }

    private static BadgeCaption CollectionCountCaption(string path, int count, string singular, string plural)
    {
        var text = $"{count} {(count == 1 ? singular : plural)}";
        return new(text, path, BadgeKind.CollectionCount, text);
    }

    private static void AddBadgeCaption(Dictionary<JsonNode, List<BadgeCaption>> captions, JsonNode anchor, BadgeCaption caption)
    {
        if (!captions.TryGetValue(anchor, out var list)) captions.Add(anchor, list = []);
        list.Add(caption);
    }

    private static void AddResponseCaptions(JsonNode? node, string path, Dictionary<JsonNode, List<BadgeCaption>> captions)
    {
        if (node is JsonArray array)
        {
            AddBadgeCaption(captions, array, CollectionCountCaption(path, array.Count, "item", "items"));
            for (var i = 0; i < array.Count; i++)
                AddResponseCaptions(array[i], $"{path}[{i}]", captions);
        }
        else if (node is JsonObject obj)
        {
            foreach (var (name, value) in obj)
                AddResponseCaptions(value, $"{path}.{name}", captions);
        }
        else if (node is JsonValue value && value.TryGetValue<string>(out var text))
        {
            if (CronDescription.Describe(text) is { } schedule)
            {
                AddBadgeCaption(captions, value, new($"Cron · {schedule}\nTime zone depends on the scheduler.",
                    path, BadgeKind.Cron, schedule));
            }
            else if (text.AsSpan().TrimStart() is ['{' or '[', ..])
            {
                try
                {
                    using var embedded = JsonDocument.Parse(text);
                    AddBadgeCaption(captions, value, new("View formatted JSON", path, BadgeKind.JsonPreview, "View JSON"));
                }
                catch (JsonException)
                {
                    // This string starts with a JSON delimiter but is ordinary response text.
                }
            }
        }
    }

    private static IReadOnlyList<JsonFieldOverlay.Annotation> LocateBadges(string json, JsonNode? root,
        Dictionary<JsonNode, List<BadgeCaption>> captions)
    {
        var utf8 = Encoding.UTF8.GetBytes(json);
        var reader = new Utf8JsonReader(utf8);
        reader.Read();
        var positions = new List<(int ByteOffset, BadgeCaption Caption, int ByteLength)>();
        CollectBadgePositions(ref reader, root, captions, positions);

        var annotations = new List<JsonFieldOverlay.Annotation>(positions.Count);
        int previous = 0, charOffset = 0;
        foreach (var (position, caption, byteLength) in positions.OrderBy(position => position.ByteOffset))
        {
            charOffset += Encoding.UTF8.GetCharCount(utf8.AsSpan(previous, position - previous));
            var length = Encoding.UTF8.GetCharCount(utf8.AsSpan(position, byteLength));
            annotations.Add(new(charOffset, caption.Text, caption.Path, caption.Kind, length, caption.Label, caption.CanManage));
            previous = position;
        }
        return annotations;
    }

    private static void CollectBadgePositions(ref Utf8JsonReader reader, JsonNode? node,
        Dictionary<JsonNode, List<BadgeCaption>> captions, List<(int ByteOffset, BadgeCaption Caption, int ByteLength)> positions)
    {
        if (node is JsonObject obj)
        {
            var start = (int)reader.TokenStartIndex;
            var seconds = start;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var name = reader.GetString()!;
                if (name == "seconds") seconds = (int)reader.TokenStartIndex;
                reader.Read();
                CollectBadgePositions(ref reader, obj[name], captions, positions);
            }
            if (captions.TryGetValue(obj, out var objectCaptions))
                foreach (var caption in objectCaptions)
                    positions.Add((caption.Kind == BadgeKind.Timestamp ? seconds : start, caption, 0));
        }
        else if (node is JsonArray array)
        {
            if (captions.TryGetValue(array, out var arrayCaptions))
                foreach (var caption in arrayCaptions)
                    positions.Add(((int)reader.TokenStartIndex, caption, 0));
            foreach (var item in array)
            {
                reader.Read();
                CollectBadgePositions(ref reader, item, captions, positions);
            }
            reader.Read();
        }
        else if (node is not null && captions.TryGetValue(node, out var scalarCaptions))
            foreach (var caption in scalarCaptions)
                positions.Add(((int)reader.TokenStartIndex, caption, (int)(reader.BytesConsumed - reader.TokenStartIndex)));
    }
}
