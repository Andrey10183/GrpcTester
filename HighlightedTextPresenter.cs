using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Utilities;

namespace GrpcTester;

public abstract class HighlightedTextPresenter : TextPresenter
{
    protected HighlightedTextPresenter() => ActualThemeVariantChanged += (_, _) => InvalidateTextLayout();

    protected abstract void AddHighlights(string text, Action<int, int, string> add);

    protected override TextLayout CreateTextLayout()
    {
        var text = Text;
        if (string.IsNullOrEmpty(text) || !string.IsNullOrEmpty(PreeditText))
            return base.CreateTextLayout();

        var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch);
        var spans = new List<ValueSpan<TextRunProperties>>();
        var styles = new Dictionary<string, TextRunProperties>();
        var start = Math.Min(SelectionStart, SelectionEnd);
        var end = Math.Max(SelectionStart, SelectionEnd);
        var selected = start < end && SelectionForegroundBrush is not null && ShowSelectionHighlight;

        AddHighlights(text, (from, length, brushKey) =>
        {
            if (!styles.TryGetValue(brushKey, out var style))
            {
                var brush = this.TryFindResource(brushKey, ActualThemeVariant, out var value) ? value as IBrush : Foreground;
                styles[brushKey] = style = new GenericTextRunProperties(typeface, FontFeatures, FontSize, foregroundBrush: brush);
            }

            var to = from + length;
            if (!selected || to <= start || from >= end)
                spans.Add(new(from, length, style));
            else
            {
                if (from < start) spans.Add(new(from, start - from, style));
                if (to > end) spans.Add(new(end, to - end, style));
            }
        });

        if (selected)
        {
            var index = spans.FindIndex(span => span.Start >= end);
            spans.Insert(index < 0 ? spans.Count : index, new(start, end - start,
                new GenericTextRunProperties(typeface, FontFeatures, FontSize, foregroundBrush: SelectionForegroundBrush)));
        }

        return new TextLayout(text, typeface, FontFeatures, FontSize, Foreground, TextAlignment,
            textStyleOverrides: spans, flowDirection: FlowDirection, lineHeight: LineHeight, letterSpacing: LetterSpacing);
    }
}
