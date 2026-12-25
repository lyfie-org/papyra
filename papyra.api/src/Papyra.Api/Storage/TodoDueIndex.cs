using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Papyra.Api.Models;

namespace Papyra.Api.Storage;

public sealed record DueTodo(
    string NoteId, string Title, int Index, string Text, bool Checked, string Due, string? DueTime,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SharedBy = null);

public sealed class TodoDueIndex(VaultState state)
{
    private sealed record Parsed(string Body, IReadOnlyList<ChecklistItem> Due);

    private readonly ConditionalWeakTable<Note, Parsed> _parsed = new();

    internal static bool Eligible(Note n) =>
        n.Kind == "todo" && !n.Trashed && !n.Archived && !n.Secure && !JournalPaths.IsJournal(n);

    private IReadOnlyList<ChecklistItem> DueItems(Note n)
    {
        var body = n.Body;
        if (_parsed.TryGetValue(n, out var hit) && ReferenceEquals(hit.Body, body)) return hit.Due;
        var due = Checklist.Parse(body).Where(i => i.Due is not null).ToArray();
        _parsed.AddOrUpdate(n, new Parsed(body, due));
        return due;
    }

    public IReadOnlyList<DueTodo> ForUser(string userId, bool includeDone = false)
    {
        var all = new List<DueTodo>();
        foreach (var note in state.SnapshotDesk(userId))
        {
            if (!Eligible(note)) continue;
            foreach (var item in DueItems(note))
            {
                if (item.Checked && !includeDone) continue;
                all.Add(new DueTodo(note.Id, note.Title, item.Index, item.Text, item.Checked, item.Due!, item.DueTime));
            }
        }
        all.Sort(Compare);
        return all;
    }

    /// <summary>The open dated items of some of an owner's lists: the ones they shared with somebody.</summary>
    public IReadOnlyList<DueTodo> ForShared(string ownerId, IReadOnlySet<string> noteIds)
    {
        var all = new List<DueTodo>();
        foreach (var note in state.SnapshotDesk(ownerId))
        {
            if (!noteIds.Contains(note.Id) || !Eligible(note)) continue;
            foreach (var item in DueItems(note))
                if (!item.Checked)
                    all.Add(new DueTodo(note.Id, note.Title, item.Index, item.Text, item.Checked, item.Due!, item.DueTime));
        }
        return all;
    }

    internal static int Compare(DueTodo a, DueTodo b)
    {
        var c = string.CompareOrdinal(a.Due, b.Due);
        if (c != 0) return c;
        if (a.DueTime is null != b.DueTime is null) return a.DueTime is null ? 1 : -1;
        c = string.CompareOrdinal(a.DueTime, b.DueTime);
        if (c != 0) return c;
        c = string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase);
        return c != 0 ? c : a.Index.CompareTo(b.Index);
    }
}
