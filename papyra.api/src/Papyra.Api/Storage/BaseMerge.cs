using System.Text.Json;
using System.Text.Json.Nodes;
using Papyra.Api.Models;

namespace Papyra.Api.Storage;

public sealed record NoteBase(
    string? Title,
    List<string>? Tags,
    string? Color,
    bool Pinned,
    bool Archived,
    string? Body,
    string? Kind = null);

public static class SaveOutcome
{
    public const string Saved = "saved";
    public const string Merged = "merged";
    public const string KeptBoth = "kept_both";
    public const string Restored = "restored";
}

public static class BaseMerge
{
    public sealed record Result(string Outcome, bool Changed);

    public static Result Apply(Note edit, NoteBase from, Note current, bool keepBody)
    {
        var fromTags = TagPolicy.Normalize(from.Tags);
        var currentTags = TagPolicy.Normalize(current.Tags);
        var fromColor = Blank(from.Color);
        var movedOn = (from.Title ?? string.Empty) != current.Title
                      || !fromTags.SequenceEqual(currentTags, StringComparer.Ordinal)
                      || fromColor != Blank(current.Color)
                      || from.Pinned != current.Pinned
                      || from.Archived != current.Archived
                      || (from.Kind is not null && KindOf(from.Kind) != current.Kind)
                      || (!keepBody && !SameText(from.Body!, current.Body));

        var text = keepBody || SameText(edit.Body, from.Body!)
            ? new NoteMerge.Result(current.Body, false)
            : SameText(from.Body!, current.Body)
                ? new NoteMerge.Result(edit.Body, false)
                : NoteMerge.Merge(from.Body!, current.Body, edit.Body);

        edit.Title = edit.Title == (from.Title ?? string.Empty) ? current.Title : edit.Title;
        edit.Color = Blank(edit.Color) == fromColor ? current.Color : edit.Color;
        edit.Pinned = edit.Pinned == from.Pinned ? current.Pinned : edit.Pinned;
        edit.Archived = edit.Archived == from.Archived ? current.Archived : edit.Archived;
        edit.Kind = from.Kind is not null && edit.Kind == KindOf(from.Kind) ? current.Kind : edit.Kind;
        edit.Tags = MergeTags(fromTags, currentTags, edit.Tags);
        edit.Body = text.Text;
        edit.Secure |= current.Secure;
        edit.Trashed = current.Trashed;
        edit.TrashedAt = current.TrashedAt;

        var changed = edit.Title != current.Title
                      || Blank(edit.Color) != Blank(current.Color)
                      || edit.Pinned != current.Pinned
                      || edit.Archived != current.Archived
                      || edit.Kind != current.Kind
                      || edit.Secure != current.Secure
                      || !edit.Tags.SequenceEqual(currentTags, StringComparer.Ordinal)
                      || edit.Body != current.Body;
        var outcome = !changed ? SaveOutcome.Saved
            : text.Conflicted ? SaveOutcome.KeptBoth
            : movedOn ? SaveOutcome.Merged
            : SaveOutcome.Saved;
        return new Result(outcome, changed);
    }

    public static List<string> MergeTags(List<string> from, List<string> current, List<string> edit)
    {
        if (from.SequenceEqual(current, StringComparer.Ordinal)) return edit;
        var removed = from.Except(edit, StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = edit.Except(from, StringComparer.OrdinalIgnoreCase);
        return TagPolicy.Normalize(current.Where(t => !removed.Contains(t)).Concat(added));
    }

    public static JsonObject Answer(Note note, string outcome, JsonSerializerOptions options)
    {
        var json = JsonSerializer.SerializeToNode(note, options)!.AsObject();
        json["outcome"] = outcome;
        return json;
    }

    private static string KindOf(string kind) =>
        string.Equals(kind, "todo", StringComparison.OrdinalIgnoreCase) ? "todo" : "note";

    private static string? Blank(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static bool SameText(string a, string b) =>
        a == b || a.Replace("\r\n", "\n").TrimEnd('\n') == b.Replace("\r\n", "\n").TrimEnd('\n');
}
