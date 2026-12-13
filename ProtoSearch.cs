using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace GrpcTester;

public partial class MainWindow
{
    private string? _protoSearchSource;
    private string _protoSearchQuery = "";
    private readonly List<int> _protoMatches = [];
    private int _protoMatchIndex = -1;

    private void ResetProtoSearch(string? source)
    {
        _protoSearchSource = source;
        ProtoSearchBox.Text = "";
        _protoSearchQuery = "";
        _protoMatches.Clear();
        _protoMatchIndex = -1;
        UpdateProtoSearchControls();
    }

    private void ProtoSearch_TextChanged(object? sender, TextChangedEventArgs e)
    {
        var query = ProtoSearchBox.Text ?? "";
        if (query == _protoSearchQuery || !ProtoPreview.IsVisible || _protoSearchSource is not { } source) return;
        _protoSearchQuery = query;
        _protoMatches.Clear();
        _protoMatchIndex = -1;
        ProtoSource.ClearSelection();

        if (query.Length > 0)
        {
            for (int position = 0; position <= source.Length - query.Length;)
            {
                var match = source.IndexOf(query, position, StringComparison.OrdinalIgnoreCase);
                if (match < 0) break;
                _protoMatches.Add(match);
                position = match + query.Length;
            }
        }

        if (_protoMatches.Count > 0) MoveProtoMatch(1);
        else UpdateProtoSearchControls();
    }

    private void MoveProtoMatch(int direction)
    {
        if (_protoMatches.Count == 0) return;
        _protoMatchIndex = (_protoMatchIndex + direction + _protoMatches.Count) % _protoMatches.Count;
        var start = _protoMatches[_protoMatchIndex];
        var end = start + _protoSearchQuery.Length;
        UpdateLayout();
        var matchStart = ProtoSource.TextLayout.HitTestTextPosition(start);
        var matchEnd = ProtoSource.TextLayout.HitTestTextPosition(end - 1);
        var offset = ProtoSourceScroll.Offset;
        var viewport = ProtoSourceScroll.Viewport;
        var left = ProtoSource.Bounds.X + matchStart.X;
        var right = ProtoSource.Bounds.X + matchEnd.Right;
        var x = left < offset.X || right > offset.X + viewport.Width ? Math.Max(0, left - 12) : offset.X;
        var y = matchStart.Top < offset.Y || matchStart.Bottom > offset.Y + viewport.Height
            ? Math.Max(0, matchStart.Top - viewport.Height / 3) : offset.Y;
        ProtoSource.SelectionStart = start;
        ProtoSource.SelectionEnd = end;
        ProtoSourceScroll.Offset = new Vector(x, y);
        UpdateProtoSearchControls();
    }

    private void UpdateProtoSearchControls()
    {
        ProtoSearchPrevious.IsEnabled = ProtoSearchNext.IsEnabled = _protoMatches.Count > 1;
        ProtoSearchCount.Text = _protoSearchQuery.Length == 0 ? "" : _protoMatches.Count == 0
            ? "No matches" : $"{_protoMatchIndex + 1} / {_protoMatches.Count}";
    }

    private void ProtoSearchPrevious_Click(object? sender, RoutedEventArgs e) => MoveProtoMatch(-1);
    private void ProtoSearchNext_Click(object? sender, RoutedEventArgs e) => MoveProtoMatch(1);

    private void ProtoPreview_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
            CloseProtoPreview();
        else if (e.Key == Key.F && e.KeyModifiers.HasFlag(OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control))
        {
            ProtoSearchBox.Focus();
            ProtoSearchBox.SelectAll();
        }
        else if (e.Key == Key.F3 || (e.Key == Key.Enter && ProtoSearchBox.IsFocused))
            MoveProtoMatch(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1);
        else return;

        e.Handled = true;
    }
}
