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
        | (?<![\w.])(?<type> \.?google\.protobuf\.
            (?: Any|Api|Duration|Empty|Enum|EnumValue|Field(?:\.Cardinality|\.Kind)?|FieldMask
              | ListValue|Method|Mixin|NullValue|Option|SourceContext|Struct|Syntax|Timestamp|Type|Value
              | (?:Bool|Bytes|Double|Float|U?Int(?:32|64)|String)Value )
          )(?![\w.])
        | \b(?<literal> true|false|inf|nan )\b
        | (?<![\w.])(?<literal> [+-]?(?:0[xX][0-9A-Fa-f]+|(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?) )(?!\w)
        | [A-Za-z_][A-Za-z_0-9]*
        | [^\s]
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant)]
    private static partial Regex Tokens();

    internal static InlineCollection Highlight(string source)
    {
        var inlines = new InlineCollection();
        var tokens = Tokens().Matches(source);
        int position = 0;
        Match? previous = null;
        for (int i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            string? brush;
            if (token.Groups["comment"].Success) brush = "SecondaryTextBrush";
            else
            {
                brush = GetBrush(token, previous, NextSignificantToken(tokens, i));
                previous = token;
            }
            if (brush is null) continue;

            if (token.Index > position)
                inlines.Add(new Run(source[position..token.Index]));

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

    private static Match? NextSignificantToken(MatchCollection tokens, int index)
    {
        while (++index < tokens.Count)
            if (!tokens[index].Groups["comment"].Success) return tokens[index];
        return null;
    }

    private static string? GetBrush(Match token, Match? previous, Match? next)
    {
        if (token.Groups["str"].Success) return "SuccessBrush";
        if (char.IsAsciiLetter(token.Value[0]) || token.Value[0] == '_')
        {
            if (previous?.Value == "rpc" && next?.Value == "(") return "ProtoMethodNameBrush";

            if (next?.Value == "{")
            {
                if (previous?.Value == "service") return "ProtoServiceNameBrush";
                if (previous?.Value == "message") return "ProtoMessageNameBrush";
            }

            if (next?.Value == "=")
                return previous is null && token.Value is "syntax" or "edition" ? "InfoBrush" : null;
            if (previous?.Value == "." || next?.Value == ".") return null;
        }

        if (token.Groups["keyword"].Success) return "InfoBrush";
        if (token.Groups["type"].Success) return "SyntaxLiteralBrush";
        return token.Groups["literal"].Success ? "ServiceBrush" : null;
    }
}
