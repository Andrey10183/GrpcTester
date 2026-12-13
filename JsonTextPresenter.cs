using System.Text.RegularExpressions;

namespace GrpcTester;

public sealed partial class JsonTextPresenter : HighlightedTextPresenter
{
    [GeneratedRegex("""
        "(?:\\[^\r\n]|[^"\\\r\n])*"? | (?<![\w.])-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?(?!\w) | \b(?:true|false|null)\b
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant)]
    private static partial Regex Tokens();

    protected override void AddHighlights(string text, Action<int, int, string> add)
    {
        foreach (var token in Tokens().EnumerateMatches(text))
        {
            var brushKey = text[token.Index] switch
            {
                '"' => text.AsSpan(token.Index + token.Length).TrimStart().StartsWith(":") ? "InfoBrush" : "SuccessBrush",
                't' or 'f' or 'n' => "SyntaxLiteralBrush",
                _ => "ServiceBrush"
            };
            add(token.Index, token.Length, brushKey);
        }
    }
}
