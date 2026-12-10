using System.Text.RegularExpressions;
using Avalonia.Controls.Documents;
using Avalonia.Markup.Xaml.MarkupExtensions;

namespace GrpcTester;

internal static partial class ProtoSyntax
{
    [GeneratedRegex("""
        (?<comment> //[^\r\n]* | /\*[\s\S]*?(?:\*/|\z) )
        | (?<str> "(?:\\[^\r\n]|[^"\\\r\n])*"? | '(?:\\[^\r\n]|[^'\\\r\n])*'? )
        | \b(?<keyword> syntax|edition|import|public|weak|package|option|message|enum|service|rpc|stream|returns|oneof|map|optional|required|repeated|reserved|extensions|extend|group|to|max )\b
        | \b(?<type> double|float|u?int(?:32|64)|sint(?:32|64)|s?fixed(?:32|64)|bool|string|bytes )\b
        | \b(?<literal> true|false|inf|nan )\b
        | (?<![\w.])(?<literal> [+-]?(?:0[xX][0-9A-Fa-f]+|(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?) )(?!\w)
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant)]
    private static partial Regex Tokens();

    internal static InlineCollection Highlight(string source)
    {
        var inlines = new InlineCollection();
        int position = 0;
        foreach (Match token in Tokens().Matches(source))
        {
            if (token.Index > position)
                inlines.Add(new Run(source[position..token.Index]));

            var brush = token.Groups["comment"].Success ? "SecondaryTextBrush"
                      : token.Groups["str"].Success ? "SuccessBrush"
                      : token.Groups["keyword"].Success ? "InfoBrush"
                      : token.Groups["type"].Success ? "SyntaxLiteralBrush"
                      : "ServiceBrush";
            inlines.Add(new Run(token.Value)
            {
                [!TextElement.ForegroundProperty] = new DynamicResourceExtension(brush)
            });
            position = token.Index + token.Length;
        }
        if (position < source.Length)
            inlines.Add(new Run(source[position..]));
        return inlines;
    }
}
