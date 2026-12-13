namespace GrpcTester;

public sealed class AddressTextPresenter : HighlightedTextPresenter
{
    protected override void AddHighlights(string text, Action<int, int, string> add)
    {
        var trimmedStart = text.AsSpan().TrimStart();
        var address = trimmedStart.TrimEnd();
        if (address.IsEmpty) return;

        var start = text.Length - trimmedStart.Length;
        var separator = FindPortSeparator(address);
        add(start, separator < 0 ? address.Length : separator, "InfoBrush");

        if (separator < 0) return;
        var port = address[(separator + 1)..];
        if (!port.IsEmpty && port.IndexOfAnyExceptInRange('0', '9') < 0)
            add(start + separator + 1, port.Length, "ServiceBrush");
    }

    private static int FindPortSeparator(ReadOnlySpan<char> address)
    {
        if (address[0] == '[')
        {
            var closingBracket = address.IndexOf(']');
            var next = closingBracket + 1;
            return closingBracket >= 0 && next < address.Length && address[next] == ':' ? next : -1;
        }

        var separator = address.IndexOf(':');
        return separator > 0 && !address[(separator + 1)..].Contains(':') ? separator : -1;
    }
}
