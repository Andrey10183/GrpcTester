using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace GrpcTester;

public partial class MainWindow
{
    private sealed record MapEdit(TextBox Editor, string Source, JsonNode Root, JsonField Field,
        ProtoDocument Document, ServiceMethod Method);
    private MapEdit? _mapEdit;

    private void EditCollection(TextBox editor, JsonFieldOverlay.Annotation annotation)
    {
        if (editor.Text is not { } source || _selectedDocument is not { } document || _selectedMethod is not { } method) return;
        try
        {
            var root = JsonNode.Parse(source);
            var field = FindAnnotatedFields(root, method.Input, "$", document)
                .FirstOrDefault(candidate => candidate.Path == annotation.Path && candidate.Kind == annotation.Kind);
            if (root is null || field is not { Parent: { } parent, Property: { } property, Collection: { } collection }) return;
            if (collection.MapKeyType is { } keyType)
            {
                _mapEdit = new(editor, source, root, field, document, method);
                MapKeyLabel.Text = $"Key ({keyType})";
                MapKeyInput.Text = "";
                MapKeyError.IsVisible = false;
                MapEntryPanel.IsVisible = true;
                MapKeyInput.Focus();
                return;
            }

            var items = field.Value as JsonArray ?? new JsonArray();
            items.Add(CreateCollectionValue(document, collection, items.Count + 1));
            if (field.Value is null) parent[property] = items;
            editor.Focus();
            ReplaceJsonRequest(editor, root);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            SetStatus($"Could not edit collection: {ex.Message}", "ErrorBrush");
        }
    }

    private JsonNode? CreateCollectionValue(ProtoDocument document, ProtoField field, int ordinal) =>
        JsonSerializer.SerializeToNode(CreateMock(document, field.Type, [], ordinal), StateJsonOptions);

    private void ApplyMapEntry_Click(object? sender, RoutedEventArgs e)
    {
        if (_mapEdit is not { } edit || edit.Field is not
            { Parent: { } parent, Property: { } property, Collection: { MapKeyType: { } keyType } collection }) return;
        if (edit.Editor.Text != edit.Source || !ReferenceEquals(_selectedDocument, edit.Document)
            || !ReferenceEquals(_selectedMethod, edit.Method))
        {
            CloseMapEntryPanel();
            SetStatus("The request changed. Open the map assistant again.", "WarningBrush");
            return;
        }

        var key = NormalizeMapKey(MapKeyInput.Text ?? "", keyType);
        if (key is null)
        {
            MapKeyError.Text = $"Enter a valid {keyType} key.";
            MapKeyError.IsVisible = true;
            return;
        }
        var map = edit.Field.Value as JsonObject ?? new JsonObject();
        if (map.Any(entry => NormalizeMapKey(entry.Key, keyType) == key))
        {
            MapKeyError.Text = "This key already exists.";
            MapKeyError.IsVisible = true;
            return;
        }

        map[key] = CreateCollectionValue(edit.Document, collection, map.Count + 1);
        if (edit.Field.Value is null) parent[property] = map;
        CloseMapEntryPanel();
        ReplaceJsonRequest(edit.Editor, edit.Root);
    }

    private static string? NormalizeMapKey(string key, string type)
    {
        try { return GrpcWireCodec.MapKeyToString(GrpcWireCodec.ParseMapKey(key, type)); }
        catch (Exception ex) when (ex is FormatException or OverflowException or InvalidDataException) { return null; }
    }

    private void CancelMapEntry_Click(object? sender, RoutedEventArgs e) => CloseMapEntryPanel();

    private void MapEntryPanel_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        CloseMapEntryPanel();
    }

    private void CloseMapEntryPanel()
    {
        MapEntryPanel.IsVisible = false;
        _mapEdit?.Editor.Focus();
        _mapEdit = null;
    }
}
