using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace GrpcTester;

public partial class MainWindow
{
    private sealed record DurationEdit(TextBox Editor, string Source, JsonFieldOverlay.Annotation Annotation,
        ProtoDocument Document, ServiceMethod Method, decimal? Original);
    private DurationEdit? _durationEdit;

    private static bool TryReadDuration(JsonNode? node, out decimal total)
    {
        total = 0;
        if (node is not JsonValue literal || !literal.TryGetValue<string>(out var text)
            || !GrpcWireCodec.TryReadDuration(text, out var seconds, out var nanos)) return false;
        total = seconds + nanos / 1_000_000_000m;
        return true;
    }

    private static string FormatDurationCaption(decimal total)
    {
        var (days, hours, minutes, seconds) = SplitDuration(total);
        var prefix = total < 0 ? "-" : "";
        var dayText = days == 0 ? "" : $"{days} d ";
        var hourText = hours == 0 ? "" : $"{hours} h ";
        var minuteText = minutes == 0 ? "" : $"{minutes} min ";
        var remainder = seconds.ToString("0.#########", CultureInfo.InvariantCulture);
        return $"{prefix}{dayText}{hourText}{minuteText}{remainder} s";
    }

    private static (long Days, int Hours, int Minutes, decimal Seconds) SplitDuration(decimal total)
    {
        var absolute = Math.Abs(total);
        var whole = (long)absolute;
        return (whole / 86400, (int)(whole / 3600 % 24), (int)(whole / 60 % 60), absolute % 60);
    }

    private void OpenDuration(TextBox editor, JsonFieldOverlay.Annotation annotation)
    {
        if (editor.Text is not { } source || _selectedDocument is not { } document || _selectedMethod is not { } method) return;
        if (annotation.Offset < 0 || annotation.Length <= 0 || annotation.Offset > source.Length - annotation.Length)
            return;
        JsonNode? literal;
        try { literal = JsonNode.Parse(source.AsSpan(annotation.Offset, annotation.Length).ToString()); }
        catch (JsonException) { return; }
        var valid = TryReadDuration(literal, out var total);
        var (days, hours, minutes, seconds) = SplitDuration(total);
        DurationDays.Value = days;
        DurationHours.Value = hours;
        DurationMinutes.Value = minutes;
        DurationSeconds.NumberFormat = CultureInfo.InvariantCulture.NumberFormat;
        DurationSeconds.Value = seconds;
        DurationNegative.IsChecked = total < 0;
        DurationError.IsVisible = false;
        _durationEdit = new(editor, source, annotation, document, method, valid ? total : null);
        DurationPanel.IsVisible = true;
        DurationDays.Focus();
    }

    private void ApplyDuration_Click(object? sender, RoutedEventArgs e)
    {
        if (_durationEdit is not { } edit) return;
        if (DurationDays.Value is not { } days || days != decimal.Truncate(days)
            || DurationHours.Value is not { } hours || hours != decimal.Truncate(hours)
            || DurationMinutes.Value is not { } minutes || minutes != decimal.Truncate(minutes)
            || DurationSeconds.Value is not { } seconds || decimal.Round(seconds, 9) != seconds)
        {
            DurationError.Text = "Enter whole days, hours and minutes, and seconds with up to 9 fractional digits.";
            DurationError.IsVisible = true;
            return;
        }

        var absolute = days * 86400 + hours * 3600 + minutes * 60 + seconds;
        if (absolute >= GrpcWireCodec.MaxDurationSeconds + 1m)
        {
            DurationError.Text = "The duration exceeds the protobuf Duration range.";
            DurationError.IsVisible = true;
            return;
        }

        if (edit.Editor.Text != edit.Source || !ReferenceEquals(_selectedDocument, edit.Document)
            || !ReferenceEquals(_selectedMethod, edit.Method))
        {
            CloseDurationPanel();
            SetStatus("The request changed. Open the Duration assistant again.", "WarningBrush");
            return;
        }

        var total = DurationNegative.IsChecked == true ? -absolute : absolute;
        CloseDurationPanel();
        if (edit.Original != total)
        {
            var value = total.ToString("0.#########", CultureInfo.InvariantCulture) + "s";
            ReplaceJsonLiteral(edit.Editor, edit.Annotation, JsonSerializer.Serialize(value));
        }
    }

    private void CancelDuration_Click(object? sender, RoutedEventArgs e) => CloseDurationPanel();

    private void DurationPanel_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        CloseDurationPanel();
    }

    private void CloseDurationPanel()
    {
        DurationPanel.IsVisible = false;
        _durationEdit?.Editor.Focus();
        _durationEdit = null;
    }
}
