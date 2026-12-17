using System.Globalization;

namespace GrpcTester;

internal static class CronDescription
{
    private static readonly string[] Months = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];
    private static readonly string[] Weekdays = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"];
    private static readonly (int Min, int Max, string[]? Names)[] Limits =
        [(0, 59, null), (0, 23, null), (1, 31, null), (1, 12, Months), (0, 7, Weekdays)];

    public static string? Describe(string expression)
    {
        if (expression.Length > 512 || expression.IndexOfAny(['\n', '\r']) >= 0) return null;
        var text = expression.Trim(' ', '\t');
        var macro = text switch
        {
            "@yearly" or "@annually" => "At midnight on Jan 1",
            "@monthly" => "At midnight on the first day of each month",
            "@weekly" => "At midnight on Sunday",
            "@daily" or "@midnight" => "At midnight every day",
            "@hourly" => "At the start of every hour",
            "@reboot" => "At scheduler startup",
            _ => null
        };
        if (macro is not null) return macro;

        var fields = text.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != Limits.Length) return null;
        var values = new int[fields.Length][];
        for (var index = 0; index < fields.Length; index++)
        {
            var (min, max, names) = Limits[index];
            var parsed = ParseField(fields[index], min, max, names);
            if (parsed is null) return null;
            values[index] = parsed;
        }

        var minutes = values[0];
        var hours = values[1];
        var time = hours.Length == 1 && minutes.Length == 1
            ? FormattableString.Invariant($"At {hours[0]:00}:{minutes[0]:00}")
            : DescribeTime(fields[0], minutes, hours);
        var details = new List<string> { time };
        var monthDays = fields[2] == "*" ? null : "day " + FormatValues(values[2]);
        var weekdays = fields[4] == "*" ? null : FormatValues(values[4], Weekdays);
        if (monthDays is not null && weekdays is not null)
            details.Add($"{monthDays} {(fields[2].StartsWith('*') || fields[4].StartsWith('*') ? "and" : "or")} {weekdays}");
        else if ((monthDays ?? weekdays) is { } day)
            details.Add(day);
        if (fields[3] != "*") details.Add(FormatValues(values[3], Months, 1));
        return string.Join(" · ", details);
    }

    private static string DescribeTime(string minuteField, int[] minutes, int[] hours)
    {
        var time = "Minute " + FormatValues(minutes);
        if (minutes.Length == 60) time = "Every minute";
        else if (minuteField.StartsWith("*/", StringComparison.Ordinal) && !minuteField.Contains(',') &&
                 minutes is [0, var step, ..])
            time = 60 % step == 0 ? $"Every {step} minutes" : $"Every {step} minutes within each hour";

        if (hours.Length != 24) return time + " · hour " + FormatValues(hours);
        return minutes is [0] ? "At the start of every hour" : time;
    }

    private static int[]? ParseField(string field, int min, int max, string[]? names)
    {
        var values = new SortedSet<int>();
        foreach (var item in field.Split(','))
        {
            var stepParts = item.Split('/');
            var bounds = stepParts[0].Split('-');
            var step = 1;
            var first = min;
            var last = max;
            if (stepParts.Length > 2 || stepParts.Length == 2 &&
                (!TryNumber(stepParts[1], out step) || step is < 1 || step > max - min + 1)) return null;
            if (stepParts[0] != "*")
            {
                if (!TryValue(bounds[0], min, max, names, out first)) return null;
                last = first;
                if (bounds.Length > 2 || bounds.Length == 1 && stepParts.Length == 2 ||
                    bounds.Length == 2 && (!TryValue(bounds[1], min, max, names, out last) || last < first)) return null;
            }
            for (var value = first; value <= last; value += step)
                values.Add(ReferenceEquals(names, Weekdays) && value == 7 ? 0 : value);
        }
        return values.ToArray();
    }

    private static bool TryValue(string text, int min, int max, string[]? names, out int result)
    {
        if (TryNumber(text, out result)) return result >= min && result <= max;
        if (names is null) return false;
        var index = Array.FindIndex(names, name => string.Equals(name, text, StringComparison.OrdinalIgnoreCase));
        result = index + min;
        return index >= 0;
    }

    private static bool TryNumber(string text, out int number)
    {
        number = 0;
        return text.All(char.IsAsciiDigit) &&
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number);
    }

    private static string FormatValues(int[] values, string[]? names = null, int offset = 0)
    {
        string Format(int value) => names?[value - offset] ?? value.ToString(CultureInfo.InvariantCulture);

        var ranges = new List<string>();
        for (var first = 0; first < values.Length;)
        {
            var last = first;
            while (last + 1 < values.Length && values[last + 1] == values[last] + 1) last++;
            ranges.Add(last == first ? Format(values[first]) : $"{Format(values[first])}–{Format(values[last])}");
            first = last + 1;
        }
        return string.Join(", ", ranges);
    }
}
