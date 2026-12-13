using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace GrpcTester;

public partial class MainWindow
{
    private sealed record AnyEdit(TextBox Editor, string Source, JsonNode Root, JsonObject Value,
        ProtoDocument Document, ServiceMethod Method, string[] Types);
    private AnyEdit? _anyEdit;

    private static string? ReadAnyType(JsonObject any) =>
        any["@type"] is JsonValue value && value.TryGetValue<string>(out var url) && url is not null
        && url[(url.LastIndexOf('/') + 1)..] is { Length: > 0 } type ? type : null;

    private void OpenAny(TextBox editor, string path)
    {
        if (editor.Text is not { } source || _selectedDocument is not { } document || _selectedMethod is not { } method) return;
        try
        {
            var root = JsonNode.Parse(source);
            var field = FindAnnotatedFields(root, method.Input, "$", document)
                .FirstOrDefault(candidate => candidate.Path == path && candidate.Kind == JsonFieldOverlay.BadgeKind.Any);
            if (root is null || field?.Value is not JsonObject value) return;
            var types = document.Messages.Keys.Order(StringComparer.Ordinal).ToArray();
            _anyEdit = new(editor, source, root, value, document, method, types);
            AnyTypeFilter.Text = "";
            RefreshAnyTypes();
            AnyTypePanel.IsVisible = true;
            AnyTypeFilter.Focus();
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            SetStatus($"Could not open Any type selector: {ex.Message}", "ErrorBrush");
        }
    }

    private void AnyTypeFilter_TextChanged(object? sender, TextChangedEventArgs e) => RefreshAnyTypes();

    private void RefreshAnyTypes()
    {
        if (_anyEdit is not { } edit) return;
        var selected = AnyTypes.SelectedItem as string ?? ReadAnyType(edit.Value);
        var query = AnyTypeFilter.Text?.Trim() ?? "";
        var matches = edit.Types.Where(type => type.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        AnyTypes.ItemsSource = matches;
        AnyTypes.SelectedItem = matches.Contains(selected) ? selected : matches.FirstOrDefault();
        if (AnyTypes.SelectedItem is { } item) AnyTypes.ScrollIntoView(item);
        AnyTypeEmpty.IsVisible = matches.Length == 0;
        AnyTypeApply.IsEnabled = matches.Length > 0;
    }

    private void ApplyAnyType_Click(object? sender, RoutedEventArgs e)
    {
        if (_anyEdit is not { } edit || AnyTypes.SelectedItem is not string type) return;
        if (edit.Editor.Text != edit.Source || !ReferenceEquals(_selectedDocument, edit.Document)
            || !ReferenceEquals(_selectedMethod, edit.Method))
        {
            CloseAnyPanel();
            SetStatus("The request changed. Open the Any type selector again.", "WarningBrush");
            return;
        }
        if (ReadAnyType(edit.Value) == type)
        {
            CloseAnyPanel();
            return;
        }

        var newValue = new JsonObject { ["@type"] = $"type.googleapis.com/{type}" };
        var model = type == TimestampType ? "1970-01-01T00:00:00Z" : CreateMock(edit.Document, type, []);
        var payload = JsonSerializer.SerializeToNode(model, StateJsonOptions);
        if (GrpcWireCodec.IsSpecialJsonWkt(type))
            newValue["value"] = payload;
        else if (payload is JsonObject message)
            foreach (var (name, value) in message) newValue[name] = value?.DeepClone();

        var root = edit.Root;
        if (ReferenceEquals(root, edit.Value)) root = newValue;
        else edit.Value.ReplaceWith(newValue);
        CloseAnyPanel();
        ReplaceJsonRequest(edit.Editor, root);
    }

    private void CancelAnyType_Click(object? sender, RoutedEventArgs e) => CloseAnyPanel();

    private void AnyTypePanel_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        CloseAnyPanel();
    }

    private void CloseAnyPanel()
    {
        AnyTypePanel.IsVisible = false;
        AnyTypes.ItemsSource = null;
        _anyEdit?.Editor.Focus();
        _anyEdit = null;
    }
}
