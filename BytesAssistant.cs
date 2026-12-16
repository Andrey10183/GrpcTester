using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace GrpcTester;

public partial class MainWindow
{
    private enum BytesFormat { Utf8, Hex, Base64 }

    private sealed record BytesEdit(TextBox Editor, string Source, JsonFieldOverlay.Annotation Annotation,
        ProtoDocument Document, ServiceMethod Method, int StreamRequest);

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private BytesEdit? _bytesEdit;
    private BytesFormat _bytesFormat;
    private bool _changingBytesFormat;
    private bool _bytesFileBusy;
    private byte[]? _originalBytes;
    private string? _originalBytesInput;

    private static bool IsBytesType(string type) => type is "bytes" or "google.protobuf.BytesValue";

    private static string FormatByteCount(int count) => $"{count} {(count == 1 ? "byte" : "bytes")}";

    private void OpenBytes(TextBox editor, JsonFieldOverlay.Annotation annotation)
    {
        if (editor.Text is not { } source || _selectedDocument is not { } document || _selectedMethod is not { } method ||
            annotation.Offset < 0 || annotation.Length <= 0 || annotation.Offset > source.Length - annotation.Length) return;
        try
        {
            var encoded = JsonSerializer.Deserialize<string>(source.AsSpan(annotation.Offset, annotation.Length));
            if (encoded is null) return;
            _bytesEdit = new(editor, source, annotation, document, method, _selectedStreamRequest);
            var valid = TryDecodeBytes(encoded, BytesFormat.Base64, out var data);
            var format = valid ? BytesFormat.Hex : BytesFormat.Base64;
            var text = encoded;
            if (valid && TryFormatBytes(data, BytesFormat.Utf8, out var utf8) &&
                IsDisplayableUtf8(utf8))
            {
                format = BytesFormat.Utf8;
                text = utf8;
            }
            else if (valid) text = Convert.ToHexString(data);

            BytesInput.IsReadOnly = editor.IsReadOnly;
            BytesApplyButton.IsVisible = !editor.IsReadOnly;
            BytesLoadFileButton.IsVisible = !editor.IsReadOnly;
            BytesSaveFileButton.IsVisible = editor.IsReadOnly;
            BytesCloseButton.Content = editor.IsReadOnly ? "Close" : "Cancel";
            BytesPanelTitle.Text = editor.IsReadOnly ? "View bytes" : "Edit bytes";
            SetBytesDisplay(format, text, valid ? data : null);
            BytesPanel.IsVisible = true;
            RefreshBytesCount();
            BytesInput.Focus();
        }
        catch (JsonException)
        {
            // The request may still be changing.
        }
    }

    private void SetBytesDisplay(BytesFormat format, string text, byte[]? data)
    {
        _changingBytesFormat = true;
        try
        {
            _bytesFormat = format;
            BytesFormatPicker.SelectedIndex = (int)format;
            BytesInput.Text = text;
            _originalBytesInput = BytesInput.Text;
            _originalBytes = data;
        }
        finally { _changingBytesFormat = false; }
    }

    private void BytesFormat_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        var index = sender is ComboBox picker ? picker.SelectedIndex : -1;
        if (_changingBytesFormat || _bytesEdit is null || index < 0 || index == (int)_bytesFormat) return;
        var target = (BytesFormat)index;
        if (!TryReadBytesInput(out var data))
        {
            BytesFormatPicker.SelectedIndex = (int)_bytesFormat;
            RefreshBytesCount();
            return;
        }
        if (!TryFormatBytes(data, target, out var text))
        {
            BytesFormatPicker.SelectedIndex = (int)_bytesFormat;
            BytesError.Text = "These bytes are not valid UTF-8. Use Hex or Base64.";
            BytesError.IsVisible = true;
            return;
        }
        SetBytesDisplay(target, text, data);
        RefreshBytesCount();
    }

    private void BytesInput_TextChanged(object? sender, TextChangedEventArgs e)
    {
        if (!_changingBytesFormat && _bytesEdit is not null) RefreshBytesCount();
    }

    private void RefreshBytesCount()
    {
        var valid = TryReadBytesInput(out var data);
        BytesCount.Text = valid ? FormatByteCount(data.Length) : "";
        BytesError.IsVisible = !valid;
        BytesError.Text = $"Enter valid {_bytesFormat switch { BytesFormat.Utf8 => "UTF-8 text", BytesFormat.Hex => "hexadecimal bytes", _ => "Base64" }}.";
        UpdateBytesFileControls(valid);
    }

    private static bool IsDisplayableUtf8(string text) =>
        !text.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n'));

    private bool TryReadBytesInput(out byte[] data)
    {
        if (_originalBytes is { } original && BytesInput.Text == _originalBytesInput)
        {
            data = original;
            return true;
        }
        return TryDecodeBytes(BytesInput.Text ?? "", _bytesFormat, out data);
    }

    private static bool TryDecodeBytes(string text, BytesFormat format, out byte[] data)
    {
        try
        {
            data = format switch
            {
                BytesFormat.Utf8 => StrictUtf8.GetBytes(text),
                BytesFormat.Hex => Convert.FromHexString(string.Concat(text.Where(c => !char.IsWhiteSpace(c)))),
                _ => Convert.FromBase64String(text)
            };
            return true;
        }
        catch (Exception ex) when (ex is FormatException or EncoderFallbackException)
        {
            data = [];
            return false;
        }
    }

    private static bool TryFormatBytes(byte[] data, BytesFormat format, out string text)
    {
        try
        {
            text = format switch
            {
                BytesFormat.Utf8 => StrictUtf8.GetString(data),
                BytesFormat.Hex => Convert.ToHexString(data),
                _ => Convert.ToBase64String(data)
            };
            return true;
        }
        catch (DecoderFallbackException)
        {
            text = "";
            return false;
        }
    }

    private void ApplyBytes_Click(object? sender, RoutedEventArgs e)
    {
        if (_bytesFileBusy || _bytesEdit is not { Editor.IsReadOnly: false } edit || !TryReadBytesInput(out var data)) return;
        if (edit.Editor.Text != edit.Source || !ReferenceEquals(_selectedDocument, edit.Document) ||
            !ReferenceEquals(_selectedMethod, edit.Method) ||
            (ReferenceEquals(edit.Editor, StreamRequestEditor) && edit.StreamRequest != _selectedStreamRequest))
        {
            CloseBytesPanel();
            SetStatus("The request changed. Open the bytes assistant again.", "WarningBrush");
            return;
        }
        CloseBytesPanel();
        ReplaceJsonLiteral(edit.Editor, edit.Annotation, JsonSerializer.Serialize(Convert.ToBase64String(data)));
    }

    private async void LoadBytesFile_Click(object? sender, RoutedEventArgs e)
    {
        if (_bytesFileBusy || _bytesEdit is not { Editor.IsReadOnly: false } edit) return;
        SetBytesFileBusy(true);
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Load bytes from a file",
                FileTypeFilter = [FilePickerFileTypes.All]
            });
            if (files.Count == 0) return;
            using var file = files[0];
            if (!IsBytesPanelCurrent(edit)) return;
            await using var input = await file.OpenReadAsync();
            using var buffer = new MemoryStream();
            await input.CopyToAsync(buffer);
            if (!IsBytesPanelCurrent(edit)) return;

            var data = buffer.ToArray();
            var format = _bytesFormat;
            if (!TryFormatBytes(data, format, out var text) || (format == BytesFormat.Utf8 && !IsDisplayableUtf8(text)))
            {
                format = BytesFormat.Base64;
                text = Convert.ToBase64String(data);
            }
            SetBytesDisplay(format, text, data);
            RefreshBytesCount();
        }
        catch (Exception ex) { ShowBytesFileError(edit, $"Could not load file: {ex.Message}"); }
        finally { SetBytesFileBusy(false); }
    }

    private async void SaveBytesFile_Click(object? sender, RoutedEventArgs e)
    {
        if (_bytesFileBusy || _bytesEdit is not { Editor.IsReadOnly: true } edit || !TryReadBytesInput(out var data)) return;
        SetBytesFileBusy(true);
        try
        {
            using var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save response bytes",
                SuggestedFileName = "response",
                DefaultExtension = "bin",
                FileTypeChoices = [new FilePickerFileType("Binary file") { Patterns = ["*.bin"] }, FilePickerFileTypes.All],
                ShowOverwritePrompt = true
            });
            if (file is null || !IsBytesPanelCurrent(edit)) return;
            if (file.TryGetLocalPath() is { } path)
                await WriteFileAtomicallyAsync(path, temporaryPath => File.WriteAllBytesAsync(temporaryPath, data));
            else
            {
                await using var output = await file.OpenWriteAsync();
                if (output.CanSeek) output.SetLength(0);
                await output.WriteAsync(data);
            }
            if (IsBytesPanelCurrent(edit))
            {
                BytesError.IsVisible = false;
                SetStatus($"Saved {FormatByteCount(data.Length)} to {file.Name}", "SuccessBrush");
            }
        }
        catch (Exception ex) { ShowBytesFileError(edit, $"Could not save file: {ex.Message}"); }
        finally { SetBytesFileBusy(false); }
    }

    private bool IsBytesPanelCurrent(BytesEdit edit) => !_isClosed && ReferenceEquals(edit, _bytesEdit);

    private void ShowBytesFileError(BytesEdit edit, string message)
    {
        if (!IsBytesPanelCurrent(edit)) return;
        BytesError.Text = message;
        BytesError.IsVisible = true;
    }

    private void SetBytesFileBusy(bool busy)
    {
        _bytesFileBusy = busy;
        if (!_isClosed) UpdateBytesFileControls(TryReadBytesInput(out _));
    }

    private void UpdateBytesFileControls(bool valid)
    {
        BytesInput.IsEnabled = BytesFormatPicker.IsEnabled = BytesLoadFileButton.IsEnabled = !_bytesFileBusy;
        BytesApplyButton.IsEnabled = BytesSaveFileButton.IsEnabled = !_bytesFileBusy && valid;
    }

    private void CloseBytes_Click(object? sender, RoutedEventArgs e) => CloseBytesPanel();

    private void BytesPanel_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        CloseBytesPanel();
    }

    private void CloseBytesPanel()
    {
        BytesPanel.IsVisible = false;
        _bytesEdit?.Editor.Focus();
        _bytesEdit = null;
        _originalBytes = null;
        _originalBytesInput = null;
        BytesInput.Text = "";
    }
}
