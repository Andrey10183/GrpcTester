using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;

namespace GrpcTester;

public partial class MainWindow
{
    private sealed record CollectionEdit(TextBox Editor, string Source, JsonNode Root, JsonField Field,
        ProtoDocument Document, ServiceMethod Method, int StreamRequest, bool Manage);
    private CollectionEdit? _collectionEdit;
    private Func<JsonNode?>? _readCollectionValue;

    private void EditCollection(TextBox editor, JsonFieldOverlay.Annotation annotation, bool manage)
    {
        if (editor.Text is not { } source || _selectedDocument is not { } document || _selectedMethod is not { } method) return;
        try
        {
            var root = JsonNode.Parse(source);
            var field = FindAnnotatedFields(root, method.Input, "$", document)
                .FirstOrDefault(candidate => candidate.Path == annotation.Path && candidate.Kind == annotation.Kind);
            if (root is null || field is not { Parent: { } parent, Property: { } property, Collection: { } collection }) return;
            if (manage || collection.MapKeyType is not null)
            {
                OpenCollectionPanel(new(editor, source, root, field, document, method, _selectedStreamRequest, manage));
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

    private void OpenCollectionPanel(CollectionEdit edit)
    {
        if (edit.Manage)
        {
            var choices = edit.Field.Value switch
            {
                JsonArray array => array.Select((value, index) => $"{index + 1}. {CollectionValuePreview(value)}").ToArray(),
                JsonObject map => map.Select(entry => JsonSerializer.Serialize(entry.Key)).ToArray(),
                _ => []
            };
            if (choices.Length == 0) return;
            CollectionEditTitle.Text = edit.Field.Kind == JsonFieldOverlay.BadgeKind.Map ? "Map entries" : "List items";
            CollectionChoices.ItemsSource = choices;
            CollectionChoices.SelectedIndex = -1;
        }
        else if (edit.Field.Collection?.MapKeyType is { } keyType)
        {
            CollectionEditTitle.Text = "Add map entry";
            SetMapKeyInput(keyType, "");
        }
        else return;

        _collectionEdit = edit;
        MapKeyFields.IsVisible = !edit.Manage;
        CollectionChoices.IsVisible = edit.Manage;
        CollectionValueForm.IsVisible = false;
        CollectionEditError.IsVisible = false;
        CollectionValueEdit.IsVisible = edit.Manage;
        CollectionValueEdit.IsEnabled = false;
        CollectionEditApply.Content = edit.Manage ? "Remove" : "Add";
        CollectionEditApply.Classes.Set("destructiveAction", edit.Manage);
        CollectionEditApply.IsEnabled = !edit.Manage;
        CollectionEditPanel.IsVisible = true;
        if (edit.Manage) CollectionChoices.Focus();
        else MapKeyInput.Focus();
    }

    private static string CollectionValuePreview(JsonNode? value)
    {
        var json = value?.ToJsonString() ?? "null";
        return json.Length > 90 ? json[..90] + "…" : json;
    }

    private void ApplyCollectionEdit_Click(object? sender, RoutedEventArgs e)
    {
        if (_collectionEdit is not { } edit) return;
        if (edit.Editor.Text != edit.Source || !ReferenceEquals(_selectedDocument, edit.Document)
            || !ReferenceEquals(_selectedMethod, edit.Method)
            || (ReferenceEquals(edit.Editor, StreamRequestEditor) && edit.StreamRequest != _selectedStreamRequest))
        {
            CloseCollectionPanel();
            SetStatus("The request changed. Open the collection assistant again.", "WarningBrush");
            return;
        }

        if (_readCollectionValue is { } read)
        {
            if (!TrySaveCollectionValue(edit, read)) return;
        }
        else if (edit.Manage)
        {
            var index = CollectionChoices.SelectedIndex;
            if (index < 0) return;
            if (edit.Field.Value is JsonArray array) array.RemoveAt(index);
            else if (edit.Field.Value is JsonObject map) map.Remove(map.ElementAt(index).Key);
            else return;
        }
        else if (!TryAddMapEntry(edit)) return;

        CloseCollectionPanel();
        ReplaceJsonRequest(edit.Editor, edit.Root);
    }

    private void BeginCollectionValueEdit_Click(object? sender, RoutedEventArgs e)
    {
        if (_collectionEdit is not { Manage: true, Field.Collection: { } field } edit || CollectionChoices.SelectedIndex < 0) return;
        var index = CollectionChoices.SelectedIndex;
        var entry = (edit.Field.Value as JsonObject)?.GetAt(index);
        var value = edit.Field.Value switch
        {
            JsonArray array => array[index],
            _ => entry?.Value
        };
        CollectionEditTitle.Text = entry is null ? "Edit value" : "Edit map entry";
        CollectionValueFields.Children.Clear();
        if (entry is { } selected && field.MapKeyType is { } keyType) SetMapKeyInput(keyType, selected.Key);
        else CollectionValueFields.Children.Add(new TextBlock { Text = $"Item {index + 1}", FontSize = 12 });
        _readCollectionValue = AddValueFields(CollectionValueFields, field.Type, value);

        MapKeyFields.IsVisible = entry is not null;
        CollectionChoices.IsVisible = false;
        CollectionValueEdit.IsVisible = false;
        CollectionValueForm.IsVisible = true;
        CollectionEditError.IsVisible = false;
        CollectionEditApply.Content = "Save";
        CollectionEditApply.Classes.Remove("destructiveAction");
        CollectionEditApply.IsEnabled = true;
        var firstInput = entry is not null ? MapKeyInput : CollectionValueFields.GetLogicalDescendants().OfType<Control>()
            .FirstOrDefault(control => control is TextBox or CheckBox);
        if (firstInput?.Focus() != true) CollectionEditApply.Focus();
    }

    private static Func<JsonNode?> AddValueFields(StackPanel form, string name, JsonNode? value)
    {
        form.Children.Add(new TextBlock { Text = name, Classes = { "sectionLabel" }, TextWrapping = TextWrapping.Wrap });
        if (value is JsonObject obj)
        {
            var group = new StackPanel { Spacing = 6, Margin = new Thickness(10, 0, 0, 0) };
            form.Children.Add(group);
            var fields = obj.Select(entry => (entry.Key, Read: AddValueFields(group, entry.Key, entry.Value))).ToArray();
            return () => new JsonObject(fields.Select(field => KeyValuePair.Create(field.Key, field.Read())));
        }
        if (value is JsonArray array)
        {
            var group = new StackPanel { Spacing = 6, Margin = new Thickness(10, 0, 0, 0) };
            form.Children.Add(group);
            var items = array.Select((item, index) => AddValueFields(group, $"Item {index + 1}", item)).ToArray();
            return () => new JsonArray(items.Select(read => read()).ToArray());
        }
        var kind = value?.GetValueKind() ?? JsonValueKind.Null;
        if (kind is JsonValueKind.True or JsonValueKind.False)
        {
            var flag = new CheckBox { Content = "True", IsChecked = kind == JsonValueKind.True };
            Avalonia.Automation.AutomationProperties.SetName(flag, name);
            form.Children.Add(flag);
            return () => JsonValue.Create(flag.IsChecked == true);
        }
        var input = new TextBox
        {
            Text = kind == JsonValueKind.String ? value!.GetValue<string>() : value?.ToJsonString() ?? "",
            Watermark = kind == JsonValueKind.Null ? "null" : null,
            AcceptsReturn = kind == JsonValueKind.String,
            TextWrapping = TextWrapping.Wrap
        };
        Avalonia.Automation.AutomationProperties.SetName(input, name);
        form.Children.Add(input);
        return () =>
        {
            var text = input.Text ?? "";
            if (kind == JsonValueKind.Number)
            {
                var number = JsonNode.Parse(text);
                return number?.GetValueKind() == JsonValueKind.Number ? number : throw new InvalidDataException($"Enter a number for {name}.");
            }
            return kind == JsonValueKind.Null && text.Length == 0 ? null : JsonValue.Create(text);
        };
    }

    private bool TrySaveCollectionValue(CollectionEdit edit, Func<JsonNode?> read)
    {
        if (edit.Field.Collection is not { } field || CollectionChoices.SelectedIndex < 0) return false;
        try
        {
            JsonNode? ReadValidatedValue()
            {
                var value = read();
                GrpcWireCodec.ValidateFieldValue(field, value, edit.Document.Messages, edit.Document.Enums);
                return value;
            }

            var index = CollectionChoices.SelectedIndex;
            if (edit.Field.Value is JsonArray array) array[index] = ReadValidatedValue();
            else if (edit.Field.Value is JsonObject map && field.MapKeyType is { } keyType)
            {
                var key = ValidateMapKeyInput(map, keyType, map.GetAt(index).Key);
                if (key is null) return false;
                map.SetAt(index, key, ReadValidatedValue());
            }
            else return false;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException or FormatException or ArgumentException or OverflowException)
        {
            CollectionEditError.Text = ex.Message;
            CollectionEditError.IsVisible = true;
            return false;
        }
    }

    private bool TryAddMapEntry(CollectionEdit edit)
    {
        if (edit.Field is not { Parent: { } parent, Property: { } property, Collection: { MapKeyType: { } keyType } collection }) return false;
        var map = edit.Field.Value as JsonObject ?? new JsonObject();
        var key = ValidateMapKeyInput(map, keyType);
        if (key is null) return false;

        map[key] = CreateCollectionValue(edit.Document, collection, map.Count + 1);
        if (edit.Field.Value is null) parent[property] = map;
        return true;
    }

    private void SetMapKeyInput(string keyType, string key)
    {
        MapKeyLabel.Text = $"Key ({keyType})";
        MapKeyInput.Text = key;
    }

    private string? ValidateMapKeyInput(JsonObject map, string keyType, string? originalKey = null)
    {
        var text = MapKeyInput.Text ?? "";
        var key = NormalizeMapKey(text, keyType);
        if (key is null)
        {
            CollectionEditError.Text = $"Enter a valid {keyType} key.";
            CollectionEditError.IsVisible = true;
            return null;
        }
        if (map.Any(entry => entry.Key != originalKey && NormalizeMapKey(entry.Key, keyType) == key))
        {
            CollectionEditError.Text = "This key already exists.";
            CollectionEditError.IsVisible = true;
            return null;
        }
        return text == originalKey ? originalKey : key;
    }

    private static string? NormalizeMapKey(string key, string type)
    {
        try { return GrpcWireCodec.MapKeyToString(GrpcWireCodec.ParseMapKey(key, type)); }
        catch (Exception ex) when (ex is FormatException or OverflowException or InvalidDataException) { return null; }
    }

    private void CollectionChoices_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_collectionEdit is not { Manage: true } || _readCollectionValue is not null) return;
        CollectionValueEdit.IsEnabled = CollectionEditApply.IsEnabled = CollectionChoices.SelectedIndex >= 0;
    }

    private void CancelCollectionEdit_Click(object? sender, RoutedEventArgs e) => CloseCollectionPanel();

    private void CollectionEditPanel_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        CloseCollectionPanel();
    }

    private void CloseCollectionPanel()
    {
        CollectionEditPanel.IsVisible = false;
        _collectionEdit?.Editor.Focus();
        _collectionEdit = null;
        _readCollectionValue = null;
        CollectionChoices.ItemsSource = null;
        CollectionValueFields.Children.Clear();
    }
}
