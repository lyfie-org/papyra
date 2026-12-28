using System.Text.RegularExpressions;

namespace Papyra.Api.Storage.Capture;

public enum CommandKind { Plain, Todo, Journal, Note, Today, Link, Help, Missing, Unknown, Empty }

public sealed partial record CaptureCommand(CommandKind Kind, string Text = "", string? Due = null, string? Time = null, string? Url = null)
{
    [GeneratedRegex(@"^https?://\S+$", RegexOptions.IgnoreCase)]
    private static partial Regex WholeLink();

    public static CaptureCommand Parse(string? raw, DateOnly today)
    {
        var text = (raw ?? string.Empty).Replace("\r\n", "\n").Replace("\0", string.Empty).Trim();
        if (text.Length == 0) return new CaptureCommand(CommandKind.Empty);

        if (text[0] == '/')
        {
            var parts = text.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
            var name = parts[0].ToLowerInvariant();
            var at = name.IndexOf('@');
            if (at >= 0) name = name[..at];
            var rest = parts.Length > 1 ? parts[1].Trim() : string.Empty;
            return name switch
            {
                "/today" => new CaptureCommand(CommandKind.Today),
                "/help" or "/start" => new CaptureCommand(CommandKind.Help),
                "/todo" or "/journal" or "/note" when rest.Length == 0 => new CaptureCommand(CommandKind.Missing, name),
                "/todo" => Todo(rest, today),
                "/journal" => new CaptureCommand(CommandKind.Journal, rest),
                "/note" => new CaptureCommand(CommandKind.Note, rest),
                _ => new CaptureCommand(CommandKind.Unknown, name),
            };
        }

        var lines = text.Split('\n');
        var links = lines.Select(l => l.Trim()).Where(l => WholeLink().IsMatch(l)).ToList();
        if (links.Count == 1)
        {
            var note = string.Join('\n', lines.Where(l => l.Trim() != links[0])).Trim();
            return new CaptureCommand(CommandKind.Link, note, Url: links[0]);
        }
        return new CaptureCommand(CommandKind.Plain, text);
    }

    public static CaptureCommand Todo(string text, DateOnly today)
    {
        var flat = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var (words, due, time) = DueWords.Split(flat, today);
        return new CaptureCommand(CommandKind.Todo, words, due, time);
    }

    public string TodoLine() =>
        Due is null ? Text : $"{Text} 📅 {Due}" + (Time is null ? string.Empty : $" ⏰ {Time}");
}
