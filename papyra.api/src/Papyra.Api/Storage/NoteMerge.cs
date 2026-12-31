using System.Text;
using System.Text.RegularExpressions;

namespace Papyra.Api.Storage;

public static partial class NoteMerge
{
    public sealed record Result(string Text, bool Conflicted);

    private const int MaxCells = 4_000_000;

    private sealed record Unit(string Text, string Gap, bool Item, string Key);

    private sealed record Document(string Lead, List<Unit> Units)
    {
        public string Tail => Units.Count == 0 ? string.Empty : Units[^1].Gap;
    }

    private readonly record struct Hunk(bool Ours, int Start, int End, int From, int To)
    {
        public bool Inserts => Start == End;
    }

    private sealed record Piece(Unit Unit, int Base, int Ours, int Theirs);

    [GeneratedRegex(@"^\s*(?:[-*+]|\d{1,9}[.)])(?:\s|$)")]
    private static partial Regex ItemLine();

    [GeneratedRegex(@"^(\s*)(`{3,}|~{3,})(.*)$", RegexOptions.Singleline)]
    private static partial Regex FenceLine();

    public static Result Merge(string from, string ours, string theirs)
    {
        if (ours == theirs || from == theirs) return new Result(ours, false);
        if (from == ours) return new Result(theirs, false);

        var b = Split(from);
        var o = Split(ours);
        var t = Split(theirs);
        var toOurs = Align(b.Units, o.Units);
        var toTheirs = Align(b.Units, t.Units);
        var groups = Group([.. Hunks(toOurs, o.Units.Count, true), .. Hunks(toTheirs, t.Units.Count, false)]);

        var pieces = new List<Piece>();
        var conflicted = false;
        var at = 0;

        void Keep(int until)
        {
            for (; at < until; at++)
            {
                var (was, mine, yours) = (b.Units[at], o.Units[toOurs[at]], t.Units[toTheirs[at]]);
                pieces.Add(new Piece(was with
                {
                    Text = Pick(was.Text, mine.Text, yours.Text),
                    Gap = Pick(was.Gap, mine.Gap, yours.Gap),
                }, at, toOurs[at], toTheirs[at]));
            }
        }

        for (var g = 0; g < groups.Count; g++)
        {
            var group = groups[g];
            Keep(group.Min(h => h.Start));

            foreach (var hunk in group.Where(h => h.Ours))
                for (var i = hunk.From; i < hunk.To; i++)
                    pieces.Add(new Piece(o.Units[i], -1, i, -1));

            var present = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var hunk in Nearby(groups, g).Where(h => h.Ours))
                for (var i = hunk.From; i < hunk.To; i++)
                    present[o.Units[i].Key] = present.GetValueOrDefault(o.Units[i].Key) + 1;

            var added = false;
            foreach (var hunk in group.Where(h => !h.Ours))
                for (var i = hunk.From; i < hunk.To; i++)
                {
                    var key = t.Units[i].Key;
                    if (present.GetValueOrDefault(key) > 0)
                    {
                        present[key]--;
                        continue;
                    }
                    pieces.Add(new Piece(t.Units[i], -1, -1, i));
                    added = true;
                }

            if (added && group.Any(h => h.Ours) && group.Any(h => !h.Inserts)) conflicted = true;
            at = group.Max(h => h.End);
        }
        Keep(b.Units.Count);

        var tail = Pick(b.Tail, o.Tail, t.Tail);
        return new Result(Pick(b.Lead, o.Lead, t.Lead) + Join(pieces, tail, IsLoose(o.Units)), conflicted);
    }

    private static string Pick(string from, string ours, string theirs)
    {
        if (ours == from) return theirs;
        if (theirs == from || ours == theirs) return ours;
        return theirs.Length > ours.Length ? theirs : ours;
    }

    private static bool IsLoose(List<Unit> units)
    {
        var gaps = units.Zip(units.Skip(1)).Where(p => p.First.Item && p.Second.Item).Select(p => Breaks(p.First.Gap)).ToList();
        return gaps.Count > 0 && gaps.All(n => n > 1);
    }

    private static int Breaks(string gap) => gap.Count(c => c == '\n');

    private static string Join(List<Piece> pieces, string tail, bool loose)
    {
        var text = new StringBuilder();
        for (var i = 0; i < pieces.Count; i++)
        {
            var (unit, inBase, inOurs, inTheirs) = pieces[i];
            text.Append(unit.Text);
            if (i == pieces.Count - 1)
            {
                text.Append(tail);
                break;
            }
            var next = pieces[i + 1];
            var neighbours = (inBase >= 0 && next.Base == inBase + 1)
                             || (inOurs >= 0 && next.Ours == inOurs + 1)
                             || (inTheirs >= 0 && next.Theirs == inTheirs + 1);
            if (unit.Item && next.Unit.Item)
                text.Append(neighbours && Breaks(unit.Gap) > 0 ? unit.Gap : loose ? "\n\n" : "\n");
            else
                text.Append(Breaks(unit.Gap) > (neighbours ? 0 : 1) ? unit.Gap : "\n\n");
        }
        return text.ToString();
    }

    private static Document Split(string text)
    {
        var lead = new StringBuilder();
        var units = new List<Unit>();
        var body = new StringBuilder();
        var gap = new StringBuilder();
        var (item, closed) = (false, false);
        string? fence = null;

        void Finish()
        {
            if (body.Length == 0) return;
            var content = body.ToString();
            units.Add(new Unit(content, gap.ToString(), item, content.Replace("\r", string.Empty)));
            body.Clear();
            gap.Clear();
        }

        void Append(string line, string end)
        {
            body.Append(gap).Append(line);
            gap.Clear().Append(end);
            closed = false;
        }

        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var end = i < lines.Length - 1 ? "\n" : string.Empty;
            var marker = FenceLine().Match(line);
            if (fence is not null)
            {
                Append(line, end);
                if (marker.Success && marker.Groups[2].Value[0] == fence[0] && marker.Groups[2].Length >= fence.Length
                    && string.IsNullOrWhiteSpace(marker.Groups[3].Value))
                    fence = null;
                continue;
            }
            if (string.IsNullOrWhiteSpace(line))
            {
                (body.Length == 0 ? lead : gap).Append(line).Append(end);
                closed = true;
                continue;
            }
            var startsItem = ItemLine().IsMatch(line);
            var leavesItem = marker.Success && item && marker.Groups[1].Length < 2;
            if (closed || startsItem || leavesItem || body.Length == 0)
            {
                Finish();
                item = startsItem;
            }
            Append(line, end);
            if (marker.Success) fence = marker.Groups[2].Value;
        }
        Finish();
        return new Document(lead.ToString(), units);
    }

    private static List<Hunk> Hunks(int[] match, int count, bool ours)
    {
        var hunks = new List<Hunk>();
        var (start, from) = (0, 0);
        for (var i = 0; i <= match.Length; i++)
        {
            var to = i == match.Length ? count : match[i];
            if (to < 0) continue;
            if (i > start || to > from) hunks.Add(new Hunk(ours, start, i, from, to));
            (start, from) = (i + 1, to + 1);
        }
        return hunks;
    }

    private static bool Overlaps(Hunk a, Hunk b) =>
        a.Inserts && b.Inserts ? a.Start == b.Start : a.Start < b.End && b.Start < a.End;

    private static bool Touches(Hunk a, Hunk b) => a.Start <= b.End && b.Start <= a.End;

    private static List<List<Hunk>> Group(List<Hunk> hunks)
    {
        var groups = new List<List<Hunk>>();
        foreach (var hunk in hunks.OrderBy(h => h.Start).ThenBy(h => h.End).ThenBy(h => !h.Ours))
        {
            if (groups.Count > 0 && groups[^1].Any(h => Overlaps(h, hunk))) groups[^1].Add(hunk);
            else groups.Add([hunk]);
        }
        return groups;
    }

    private static IEnumerable<Hunk> Nearby(List<List<Hunk>> groups, int g)
    {
        foreach (var hunk in groups[g]) yield return hunk;
        for (var i = g - 1; i >= 0 && groups[i].Any(h => groups[g].Any(x => Touches(h, x))); i--)
            foreach (var hunk in groups[i]) yield return hunk;
        for (var i = g + 1; i < groups.Count && groups[i].Any(h => groups[g].Any(x => Touches(h, x))); i++)
            foreach (var hunk in groups[i]) yield return hunk;
    }

    private static int[] Align(List<Unit> from, List<Unit> to)
    {
        var match = new int[from.Count];
        Array.Fill(match, -1);
        Align(from, 0, from.Count, to, 0, to.Count, match);
        return match;
    }

    private static void Align(List<Unit> a, int aStart, int aEnd, List<Unit> b, int bStart, int bEnd, int[] match)
    {
        while (aStart < aEnd && bStart < bEnd && a[aStart].Key == b[bStart].Key) match[aStart++] = bStart++;
        while (aStart < aEnd && bStart < bEnd && a[aEnd - 1].Key == b[bEnd - 1].Key) match[--aEnd] = --bEnd;
        var (n, m) = (aEnd - aStart, bEnd - bStart);
        if (n == 0 || m == 0) return;

        if ((long)n * m > MaxCells)
        {
            var (i0, j0) = (aStart, bStart);
            foreach (var (i, j) in Anchors(a, aStart, aEnd, b, bStart, bEnd))
            {
                match[i] = j;
                Align(a, i0, i, b, j0, j, match);
                (i0, j0) = (i + 1, j + 1);
            }
            if (i0 > aStart) Align(a, i0, aEnd, b, j0, bEnd, match);
            return;
        }

        var length = new int[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--)
            for (var j = m - 1; j >= 0; j--)
                length[i, j] = a[aStart + i].Key == b[bStart + j].Key
                    ? length[i + 1, j + 1] + 1
                    : Math.Max(length[i + 1, j], length[i, j + 1]);
        for (int i = 0, j = 0; i < n && j < m;)
        {
            if (a[aStart + i].Key == b[bStart + j].Key) match[aStart + i++] = bStart + j++;
            else if (length[i, j + 1] >= length[i + 1, j]) j++;
            else i++;
        }
    }

    private static List<(int A, int B)> Anchors(List<Unit> a, int aStart, int aEnd, List<Unit> b, int bStart, int bEnd)
    {
        static Dictionary<string, int> Unique(List<Unit> units, int start, int end) =>
            Enumerable.Range(start, end - start).GroupBy(i => units[i].Key).Where(g => g.Count() == 1)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var there = Unique(b, bStart, bEnd);
        var pairs = Unique(a, aStart, aEnd).Where(p => there.ContainsKey(p.Key))
            .Select(p => (A: p.Value, B: there[p.Key])).OrderBy(p => p.A).ToList();
        var tops = new List<int>();
        var before = new int[pairs.Count];
        for (var i = 0; i < pairs.Count; i++)
        {
            var (lo, hi) = (0, tops.Count);
            while (lo < hi)
            {
                var mid = (lo + hi) / 2;
                if (pairs[tops[mid]].B < pairs[i].B) lo = mid + 1;
                else hi = mid;
            }
            before[i] = lo == 0 ? -1 : tops[lo - 1];
            if (lo == tops.Count) tops.Add(i);
            else tops[lo] = i;
        }
        var chain = new List<(int, int)>();
        for (var i = tops.Count == 0 ? -1 : tops[^1]; i >= 0; i = before[i]) chain.Add(pairs[i]);
        chain.Reverse();
        return chain;
    }
}
