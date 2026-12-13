namespace Papyra.Api.Storage.Capture;

public static class CaptureUndo
{
    public static string? Remove(string body, string added)
    {
        var newline = body.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = body.Replace("\r\n", "\n").Split('\n').ToList();
        var wanted = added.Replace("\r\n", "\n").Split('\n').Select(Plain).Where(l => l.Length > 0).ToList();
        if (wanted.Count == 0) return null;

        var written = Enumerable.Range(0, lines.Count).Where(i => Plain(lines[i]).Length > 0).ToList();
        for (var start = written.Count - wanted.Count; start >= 0; start--)
        {
            if (!wanted.Select((w, k) => Plain(lines[written[start + k]]) == w).All(same => same)) continue;

            var from = written[start];
            var to = written[start + wanted.Count - 1];
            while (from > 0 && Plain(lines[from - 1]).Length == 0) from--;
            var after = lines.Skip(to + 1).ToList();
            while (after.Count > 0 && Plain(after[0]).Length == 0) after.RemoveAt(0);

            var before = lines.Take(from).ToList();
            if (before.Count == 0) return string.Join(newline, after);
            if (after.Count == 0) return string.Join(newline, before) + newline;
            var gap = to + 1 < lines.Count && Plain(lines[to + 1]).Length == 0 || Plain(lines[written[start] - 1]).Length == 0;
            return string.Join(newline, gap ? [.. before, string.Empty, .. after] : [.. before, .. after]);
        }
        return null;
    }

    private static string Plain(string line) => line.Trim().Length == 0 ? string.Empty : BlockResolver.Clean(line.TrimEnd());
}
