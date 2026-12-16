using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.TextFormatting;
using Avalonia.VisualTree;

namespace GrpcTester;

public partial class MainWindow
{
    private string? _protoSearchSource;
    private readonly PreviewSearch _protoSearch = new();
    private readonly PreviewSearch _responseJsonSearch = new();

    private sealed class PreviewSearch
    {
        private readonly List<int> _matches = [];
        private int _index;
        public string Query { get; private set; } = "";

        public void Find(string source, string query)
        {
            Query = query;
            _matches.Clear();
            _index = -1;
            if (query.Length == 0) return;
            for (var position = 0; position <= source.Length - query.Length;)
            {
                var match = source.IndexOf(query, position, StringComparison.OrdinalIgnoreCase);
                if (match < 0) break;
                _matches.Add(match);
                position = match + query.Length;
            }
        }

        public (int Start, int End)? Move(int direction)
        {
            if (_matches.Count == 0) return null;
            _index = (_index + direction + _matches.Count) % _matches.Count;
            return (_matches[_index], _matches[_index] + Query.Length);
        }

        public void UpdateControls(TextBlock counter, Button previous, Button next)
        {
            previous.IsEnabled = next.IsEnabled = _matches.Count > 1;
            counter.Text = Query.Length == 0 ? "" : _matches.Count == 0 ? "No matches" : $"{_index + 1} / {_matches.Count}";
        }
    }

    private void ResetProtoSearch(string? source)
    {
        _protoSearchSource = source;
        ProtoSearchBox.Text = "";
        _protoSearch.Find("", "");
        _protoSearch.UpdateControls(ProtoSearchCount, ProtoSearchPrevious, ProtoSearchNext);
    }

    private void ProtoSearch_TextChanged(object? sender, TextChangedEventArgs e)
    {
        var query = ProtoSearchBox.Text ?? "";
        if (query == _protoSearch.Query || !ProtoPreview.IsVisible || _protoSearchSource is not { } source) return;
        _protoSearch.Find(source, query);
        ProtoSource.ClearSelection();
        MoveProtoMatch(1);
    }

    private void MoveProtoMatch(int direction)
    {
        if (_protoSearch.Move(direction) is { } match)
        {
            UpdateLayout();
            ProtoSource.SelectionStart = match.Start;
            ProtoSource.SelectionEnd = match.End;
            ScrollPreviewMatch(ProtoSource.TextLayout, ProtoSourceScroll, ProtoSource.Bounds.X, match.Start, match.End);
        }
        _protoSearch.UpdateControls(ProtoSearchCount, ProtoSearchPrevious, ProtoSearchNext);
    }

    private void ResetResponseJsonSearch()
    {
        ResponseJsonSearchBox.Text = "";
        _responseJsonSearch.Find("", "");
        _responseJsonSearch.UpdateControls(ResponseJsonSearchCount, ResponseJsonSearchPrevious, ResponseJsonSearchNext);
    }

    private void ResponseJsonSearch_TextChanged(object? sender, TextChangedEventArgs e)
    {
        var query = ResponseJsonSearchBox.Text ?? "";
        if (query == _responseJsonSearch.Query || !ResponseJsonPreview.IsVisible) return;
        _responseJsonSearch.Find(ResponseJsonPreviewEditor.Text ?? "", query);
        ResponseJsonPreviewEditor.SelectionEnd = ResponseJsonPreviewEditor.SelectionStart;
        MoveResponseJsonMatch(1);
    }

    private void MoveResponseJsonMatch(int direction)
    {
        if (_responseJsonSearch.Move(direction) is { } match)
        {
            ResponseJsonPreviewEditor.CaretIndex = match.Start;
            ResponseJsonPreviewEditor.SelectionStart = match.Start;
            ResponseJsonPreviewEditor.SelectionEnd = match.End;
            UpdateLayout();
            if (ResponseJsonPreviewEditor.GetVisualDescendants().OfType<JsonTextPresenter>().FirstOrDefault() is { } presenter &&
                presenter.GetVisualAncestors().OfType<ScrollViewer>().FirstOrDefault() is { } scroll)
                ScrollPreviewMatch(presenter.TextLayout, scroll, presenter.Bounds.X, match.Start, match.End);
        }
        _responseJsonSearch.UpdateControls(ResponseJsonSearchCount, ResponseJsonSearchPrevious, ResponseJsonSearchNext);
    }

    private static void ScrollPreviewMatch(TextLayout layout, ScrollViewer scroll, double inset, int start, int end)
    {
        var matchStart = layout.HitTestTextPosition(start);
        var matchEnd = layout.HitTestTextPosition(end - 1);
        var offset = scroll.Offset;
        var viewport = scroll.Viewport;
        var left = inset + matchStart.X;
        var right = inset + matchEnd.Right;
        var x = left < offset.X || right > offset.X + viewport.Width ? Math.Max(0, left - 12) : offset.X;
        var y = matchStart.Top < offset.Y || matchStart.Bottom > offset.Y + viewport.Height
            ? Math.Max(0, matchStart.Top - viewport.Height / 3) : offset.Y;
        scroll.Offset = new Vector(x, y);
    }

    private void ProtoSearchPrevious_Click(object? sender, RoutedEventArgs e) => MoveProtoMatch(-1);
    private void ProtoSearchNext_Click(object? sender, RoutedEventArgs e) => MoveProtoMatch(1);
    private void ResponseJsonSearchPrevious_Click(object? sender, RoutedEventArgs e) => MoveResponseJsonMatch(-1);
    private void ResponseJsonSearchNext_Click(object? sender, RoutedEventArgs e) => MoveResponseJsonMatch(1);

    private void ProtoPreview_KeyDown(object? sender, KeyEventArgs e) =>
        HandlePreviewSearchKey(e, ProtoSearchBox, MoveProtoMatch, CloseProtoPreview);

    private void ResponseJsonPreview_KeyDown(object? sender, KeyEventArgs e) =>
        HandlePreviewSearchKey(e, ResponseJsonSearchBox, MoveResponseJsonMatch, CloseResponseJsonPreview);

    private static void HandlePreviewSearchKey(KeyEventArgs e, TextBox search, Action<int> move, Action close)
    {
        if (e.Key == Key.Escape)
            close();
        else if (e.Key == Key.F && e.KeyModifiers.HasFlag(OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control))
        {
            search.Focus();
            search.SelectAll();
        }
        else if (e.Key == Key.F3 || (e.Key == Key.Enter && search.IsFocused))
            move(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1);
        else return;

        e.Handled = true;
    }
}
