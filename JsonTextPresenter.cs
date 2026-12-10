using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Utilities;

namespace GrpcTester;

public sealed partial class JsonTextPresenter : TextPresenter
{
    [GeneratedRegex("""
        "(?:\\[^\r\n]|[^"\\\r\n])*"? | (?<![\w.])-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?(?!\w) | \b(?:true|false|null)\b
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant)]
    private static partial Regex Tokens();

    public JsonTextPresenter() => ActualThemeVariantChanged += (_, _) => InvalidateTextLayout();

    protected override TextLayout CreateTextLayout()
    {
        var text = Text;
        if (string.IsNullOrEmpty(text) || !string.IsNullOrEmpty(PreeditText))
            return base.CreateTextLayout();

        var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch);
        GenericTextRunProperties Style(string key) => new(typeface, FontFeatures, FontSize,
            foregroundBrush: this.TryFindResource(key, ActualThemeVariant, out var value) ? value as IBrush : Foreground);

        var keyStyle = Style("InfoBrush");
        var stringStyle = Style("SuccessBrush");
        var numberStyle = Style("ServiceBrush");
        var literalStyle = Style("SyntaxLiteralBrush");
        var spans = new List<ValueSpan<TextRunProperties>>();
        var start = Math.Min(SelectionStart, SelectionEnd);
        var end = Math.Max(SelectionStart, SelectionEnd);
        var selected = start < end && SelectionForegroundBrush != null && ShowSelectionHighlight;
        foreach (var token in Tokens().EnumerateMatches(text))
        {
            var from = token.Index;
            var to = from + token.Length;
            var style = text[from] switch
            {
                '"' => text.AsSpan(to).TrimStart().StartsWith(":") ? keyStyle : stringStyle,
                't' or 'f' or 'n' => literalStyle,
                _ => numberStyle
            };
            if (!selected || to <= start || from >= end)
                spans.Add(new(from, token.Length, style));
            else
            {
                if (from < start) spans.Add(new(from, start - from, style));
                if (to > end) spans.Add(new(end, to - end, style));
            }
        }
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
