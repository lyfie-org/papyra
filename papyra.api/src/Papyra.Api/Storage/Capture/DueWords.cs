using System.Globalization;
using System.Text.RegularExpressions;

namespace Papyra.Api.Storage.Capture;

public static partial class DueWords
{
    private static readonly string[] Weekdays = ["sunday", "monday", "tuesday", "wednesday", "thursday", "friday", "saturday"];
    private static readonly string[] Months =
        ["january", "february", "march", "april", "may", "june", "july", "august", "september", "october", "november", "december"];
    private static readonly HashSet<string> OrdinaryWords = new(StringComparer.Ordinal) { "sat", "sun", "wed", "tom" };
    private static readonly HashSet<string> Joiners = new(StringComparer.OrdinalIgnoreCase) { "on", "by", "at", "due", "for", "," };
    private const int LongestPhrase = 5;

    [GeneratedRegex(@"(?:^|\s)(?:at\s+)?(?:(?<h12>\d{1,2})(?::(?<m12>\d{2}))?\s*(?<half>am|pm)|(?<h24>\d{1,2}):(?<m24>\d{2}))(?=\s|$)")]
    private static partial Regex Clock();

    [GeneratedRegex(@"^(?:in\s+)?(\d{1,3})\s*(d|day|days|w|wk|wks|week|weeks)$")]
    private static partial Regex Span();

    [GeneratedRegex(@"^(?<lead>next\s+|on\s+|this\s+)?(?<word>[a-z]{3,9})$")]
    private static partial Regex Named();

    [GeneratedRegex(@"^([a-z]{3,9})\.?\s+(\d{1,2})(?:st|nd|rd|th)?$")]
    private static partial Regex MonthFirst();

    [GeneratedRegex(@"^(\d{1,2})(?:st|nd|rd|th)?\s+([a-z]{3,9})\.?$")]
    private static partial Regex DayFirst();

    public static (string Text, string? Due, string? Time) Split(string input, DateOnly today)
    {
        var text = input.Trim();
        if (Checklist.Read(text).Due is not null || text.Contains("📅", StringComparison.Ordinal)) return (text, null, null);

        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        for (var n = Math.Min(LongestPhrase, words.Length - 1); n >= 1; n--)
        {
            var phrase = string.Join(' ', words[^n..]).ToLowerInvariant().TrimEnd('.', '!', '?');
            if (TryParse(phrase, today) is not { } when) continue;
            var head = words[..^n].ToList();
            while (head.Count > 1 && Joiners.Contains(head[^1])) head.RemoveAt(head.Count - 1);
            var kept = string.Join(' ', head).TrimEnd(',', ' ');
            return (kept, JournalClock.Format(when.Date), when.Time);
        }
        return (text, null, null);
    }

    public static (DateOnly Date, string? Time)? TryParse(string phrase, DateOnly today)
    {
        var q = string.Join(' ', phrase.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (q.Length == 0) return null;

        string? time = null;
        var clock = Clock().Match(q);
        if (clock.Success)
        {
            int hours, minutes;
            if (clock.Groups["half"].Success)
            {
                hours = int.Parse(clock.Groups["h12"].Value, CultureInfo.InvariantCulture);
                minutes = clock.Groups["m12"].Success ? int.Parse(clock.Groups["m12"].Value, CultureInfo.InvariantCulture) : 0;
                if (hours is < 1 or > 12) return null;
                if (clock.Groups["half"].Value == "pm" && hours != 12) hours += 12;
                if (clock.Groups["half"].Value == "am" && hours == 12) hours = 0;
            }
            else
            {
                hours = int.Parse(clock.Groups["h24"].Value, CultureInfo.InvariantCulture);
                minutes = int.Parse(clock.Groups["m24"].Value, CultureInfo.InvariantCulture);
            }
            if (hours > 23 || minutes > 59) return null;
            time = $"{hours:00}:{minutes:00}";
            q = string.Join(' ', (q[..clock.Index] + " " + q[(clock.Index + clock.Length)..]).Split(' ', StringSplitOptions.RemoveEmptyEntries));
            if (q.Length == 0) return (today, time);
        }

        return Day(q, today, time is not null) is { } date ? (date, time) : null;
    }

    private static int Name(string word, string[] names) =>
        word.Length < 3 ? -1 : Array.FindIndex(names, n => n.StartsWith(word, StringComparison.Ordinal));

    private static DateOnly? Day(string q, DateOnly today, bool timed)
    {
        if (DateOnly.TryParseExact(q, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var iso)) return iso;
        if (q is "today" or "tonight") return today;
        if (q is "tomorrow" or "tmrw") return today.AddDays(1);
        if (q == "tom" && timed) return today.AddDays(1);
        if (q == "next week") return today.AddDays(7);

        var span = Span().Match(q);
        if (span.Success)
        {
            var count = int.Parse(span.Groups[1].Value, CultureInfo.InvariantCulture);
            return today.AddDays(count * (span.Groups[2].Value.StartsWith('w') ? 7 : 1));
        }

        var named = Named().Match(q);
        if (named.Success)
        {
            var word = named.Groups["word"].Value;
            if (OrdinaryWords.Contains(word) && !named.Groups["lead"].Success && !timed) return null;
            var index = Name(word, Weekdays);
            if (index >= 0)
            {
                var ahead = (index - (int)today.DayOfWeek + 7) % 7;
                return today.AddDays(ahead == 0 ? 7 : ahead);
            }
        }

        var first = MonthFirst().Match(q);
        if (first.Success && Name(first.Groups[1].Value, Months) is var m1 && m1 >= 0)
            return NextOf(m1 + 1, int.Parse(first.Groups[2].Value, CultureInfo.InvariantCulture), today);
        var second = DayFirst().Match(q);
        if (second.Success && Name(second.Groups[2].Value, Months) is var m2 && m2 >= 0)
            return NextOf(m2 + 1, int.Parse(second.Groups[1].Value, CultureInfo.InvariantCulture), today);
        return null;
    }

    private static DateOnly? NextOf(int month, int day, DateOnly today)
    {
        for (var year = today.Year; year <= today.Year + 4; year++)
        {
            if (day < 1 || day > DateTime.DaysInMonth(year, month)) continue;
            var candidate = new DateOnly(year, month, day);
            if (candidate >= today) return candidate;
        }
        return null;
    }
}
