using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Papyra.Api.Models;

namespace Papyra.Api.Storage;

// Version-history engine: timestamped copies of a note's .md so a truncation,
// bad sync merge, or fat-fingered edit can be rolled back. Snapshots live under
// the user's hidden .papyra dir (never the watched vault) and are throttled — at
// most one per note every MinInterval — so the 1.5s editor auto-save can't bury
// disk in micro-versions. Anything older than MaxAge is pruned on each capture.
//
// A version is only worth keeping if it reads differently. Every write used to
// archive the prior file, so a pin/colour/tag flip, a save that only stamped
// hidden `^id` anchors, or a re-save of unchanged text each produced another
// "version" identical to its neighbour — the history filled with duplicates the
// person had to click through to find a real change. Versions are therefore
// compared by content fingerprint (title + body, anchors and whitespace noise
// removed): capture skips a copy identical to the newest one, and the listing
// collapses runs of identical versions and hides any identical to the live note.
// Registered as a singleton; takes already-resolved (path-jailed) directories.
public sealed partial class SnapshotService
{
    public static readonly TimeSpan DefaultMinInterval = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);
    public static readonly TimeSpan LabelledMaxAge = TimeSpan.FromDays(30);

    public const string BeforeMerge = "before-merge";
    public const string Offline = "offline";

    private readonly ILogger<SnapshotService> _logger;
    private readonly MarkdownStorageService _storage;

    // Fingerprints keyed by path, valid while the file's size and mtime hold —
    // snapshots are immutable once written, so listing re-reads almost nothing.
    private readonly ConcurrentDictionary<string, (long Length, DateTime Mtime, string Hash)> _fingerprints = new();

    // What a plain save last wrote, per note (keyed by snapshot dir, which a
    // rename doesn't move). See IsForeign.
    private readonly ConcurrentDictionary<string, string> _saved = new();
    private readonly ConcurrentDictionary<string, string> _writers = new();

    /// <summary>
    /// A save may set this request header to <c>force</c>: it is replacing a
    /// revision its editor never adopted (the "modified externally" banner), so
    /// that revision is archived whatever the throttle says.
    /// </summary>
    public const string ForceHeader = "X-Papyra-Snapshot";

    public TimeSpan MinInterval { get; }

    public SnapshotService(ILogger<SnapshotService> logger, MarkdownStorageService storage, IConfiguration? config = null)
    {
        _logger = logger;
        _storage = storage;
        var seconds = config?.GetValue<double?>("Papyra:SnapshotMinIntervalSeconds");
        MinInterval = seconds is { } s && s >= 0 ? TimeSpan.FromSeconds(s) : DefaultMinInterval;
    }

    // One archived version: Id is the file stem (UTC ticks), TimestampUtc its time.
    public readonly record struct Snapshot(string Id, DateTime TimestampUtc);

    // Copy the current on-disk note into its snapshot dir. Captures the state
    // *before* a write overwrites it, so history is the prior saved revision.
    //
    // Skipped when the newest snapshot already holds the same content, and — unless
    // `force` — when that snapshot is younger than MinInterval (throttle). A restore
    // forces: it must always leave the version it replaces recoverable, or "undo the
    // restore" silently fails whenever the last snapshot was a few minutes old.
    //
    // Returns the id of the snapshot that now holds the file's content (the new one,
    // or the identical newest one), or null when nothing holds it (throttled, no
    // source, or the capture failed). Best-effort: never throws, never blocks the
    // actual note write.
    public async Task<string?> CaptureAsync(string noteSnapshotDir, string sourcePath, CancellationToken ct = default, bool force = false)
    {
        try
        {
            if (!File.Exists(sourcePath)) return null;

            var newest = NewestPath(noteSnapshotDir);
            if (newest is not null)
            {
                var sourceHash = FingerprintOf(sourcePath, cache: false);
                if (sourceHash is not null && sourceHash == FingerprintOf(newest))
                {
                    Prune(noteSnapshotDir);
                    return Path.GetFileNameWithoutExtension(newest);
                }

                if (!force && DateTime.UtcNow - TimeOf(newest) < MinInterval)
                {
                    Prune(noteSnapshotDir);
                    return null;
                }
            }

            Directory.CreateDirectory(noteSnapshotDir);
            var ticks = DateTime.UtcNow.Ticks;
            // Ids are ticks; two forced captures in one tick must not overwrite.
            while (File.Exists(Path.Combine(noteSnapshotDir, $"{ticks}.md"))) ticks++;
            var dest = Path.Combine(noteSnapshotDir, $"{ticks}.md");
            await AtomicCopyAsync(sourcePath, dest, ct);
            Prune(noteSnapshotDir);
            return ticks.ToString();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Snapshot capture failed for {Dir}", noteSnapshotDir);
            return null;
        }
    }

    // Archive a version that was never on disk — an editor's unsaved draft, kept
    // in History before the editor adopts a revision from outside in its place
    // (the "modified externally" banner's Review). Written through storage, so a
    // locked note's version is sealed like every other copy of it. Never throttled
    // (the person asked for it), but a copy identical to the newest one is skipped.
    // Returns the id of the version that holds `version`.
    public async Task<string> ArchiveAsync(string noteSnapshotDir, Note version, CancellationToken ct = default)
    {
        var newest = NewestPath(noteSnapshotDir);
        if (newest is not null && FingerprintOf(newest) == Fingerprint(version.Title, version.Body))
            return Path.GetFileNameWithoutExtension(newest);

        Directory.CreateDirectory(noteSnapshotDir);
        var ticks = DateTime.UtcNow.Ticks;
        while (File.Exists(Path.Combine(noteSnapshotDir, $"{ticks}.md"))) ticks++;
        await _storage.WriteAsync(Path.Combine(noteSnapshotDir, $"{ticks}.md"), version, ct, mergeExisting: false);
        Prune(noteSnapshotDir);
        return ticks.ToString();
    }

    // ── Revisions from outside ───────────────────────────────────────────────
    // The throttle exists to fold one person's stream of autosaves into a version
    // every few minutes. It must never fold away somebody else's revision: a line
    // another program appended between two of those autosaves is on disk only,
    // and the next save would replace it with nothing archived. So a plain save
    // remembers what it wrote, and a file that no longer reads that way came from
    // outside — its capture is forced (the collab save path's `externalPrior`).

    /// <summary>Record the revision a plain save just wrote to <paramref name="notePath"/>.</summary>
    public void RememberSaved(string noteSnapshotDir, string notePath, string? writer = null)
    {
        if (writer is null) _writers.TryRemove(noteSnapshotDir, out _);
        else _writers[noteSnapshotDir] = writer;
        if (FingerprintOf(notePath, cache: false) is { } hash) _saved[noteSnapshotDir] = hash;
        else _saved.TryRemove(noteSnapshotDir, out _);
    }

    /// <summary>
    /// True when the file holds a revision no plain save of this process wrote —
    /// edited outside, written by another path, or simply not seen since boot. The
    /// last costs at most one extra version per note, and only when it differs
    /// from the newest snapshot.
    /// </summary>
    public bool IsForeign(string noteSnapshotDir, string notePath)
        => !_saved.TryGetValue(noteSnapshotDir, out var saved)
           || FingerprintOf(notePath, cache: false) is not { } now
           || now != saved;

    public bool SavedByAnother(string noteSnapshotDir, string writer) =>
        _writers.TryGetValue(noteSnapshotDir, out var last) && last != writer;

    private sealed record VersionLabel(string Kind, int Uid);

    public void SetLabel(string noteSnapshotDir, string snapshotId, string kind, int uid)
    {
        try
        {
            var path = Path.Combine(noteSnapshotDir, $"{snapshotId}.label");
            if (!File.Exists(path))
                File.WriteAllText(path, JsonSerializer.Serialize(new VersionLabel(kind, uid), JsonSerializerOptions.Web));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not label snapshot {Id}", snapshotId);
        }
    }

    public string? LabelOf(string noteSnapshotDir, string snapshotId)
    {
        try
        {
            var path = Path.Combine(noteSnapshotDir, $"{snapshotId}.label");
            return File.Exists(path)
                ? JsonSerializer.Deserialize<VersionLabel>(File.ReadAllText(path), JsonSerializerOptions.Web)?.Kind
                : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return null;
        }
    }

    // ── Contributors ─────────────────────────────────────────────────────────
    // A version written by a live room also remembers *who* wrote it: a sidecar
    // `{id}.by` (JSON user ids) beside the snapshot. Written once, by whoever
    // archives the version; versions from plain saves simply have none.

    public void SetContributors(string noteSnapshotDir, string snapshotId, IReadOnlyCollection<int> uids)
    {
        try
        {
            var path = Path.Combine(noteSnapshotDir, $"{snapshotId}.by");
            if (uids.Count == 0 || File.Exists(path)) return;
            File.WriteAllText(path, JsonSerializer.Serialize(uids.Distinct().ToArray()));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not record contributors for snapshot {Id}", snapshotId);
        }
    }

    public int[] ContributorsOf(string noteSnapshotDir, string snapshotId)
    {
        try
        {
            var path = Path.Combine(noteSnapshotDir, $"{snapshotId}.by");
            return File.Exists(path) ? JsonSerializer.Deserialize<int[]>(File.ReadAllText(path)) ?? [] : [];
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return [];
        }
    }

    // Newest-first list of a note's distinct versions (id + timestamp only; no
    // bodies). A run of consecutive identical versions shows once (its newest), and
    // versions identical to the live note at `currentPath` are left out — restoring
    // one would change nothing. Non-adjacent repeats (A → B → A) are kept: they are
    // different points in time.
    public IReadOnlyList<Snapshot> List(string noteSnapshotDir, string? currentPath = null)
    {
        if (!Directory.Exists(noteSnapshotDir)) return [];

        var all = Directory.EnumerateFiles(noteSnapshotDir, "*.md")
            .Select(p => (Path: p, Stem: Path.GetFileNameWithoutExtension(p)))
            .Where(x => long.TryParse(x.Stem, out _))
            .OrderByDescending(x => long.Parse(x.Stem))
            .ToList();

        var current = currentPath is not null && File.Exists(currentPath)
            ? FingerprintOf(currentPath, cache: false)
            : null;

        var result = new List<Snapshot>(all.Count);
        string? previous = null;
        foreach (var (path, stem) in all)
        {
            var hash = FingerprintOf(path);
            if (hash is not null && (hash == previous || hash == current))
            {
                previous = hash;
                continue;
            }
            previous = hash;
            result.Add(new Snapshot(stem, new DateTime(long.Parse(stem), DateTimeKind.Utc)));
        }
        return result;
    }

    // Atomically replace `notePath` with the snapshot's bytes (tmp → fsync →
    // replace), preserving the snapshot verbatim (foreign YAML keys included).
    public async Task RestoreAsync(string snapshotPath, string notePath, CancellationToken ct = default)
    {
        var dir = Path.GetDirectoryName(notePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var tmp = Path.Combine(dir ?? ".", $"{Guid.NewGuid():N}.tmp");
        await AtomicCopyAsync(snapshotPath, tmp, ct, fsyncDest: false);

        if (File.Exists(notePath))
            File.Replace(tmp, notePath, destinationBackupFileName: null);
        else
            File.Move(tmp, notePath, overwrite: true);

        // The restored version is already in history; the next save over it isn't
        // replacing anything from outside.
        RememberSaved(Path.GetDirectoryName(snapshotPath) ?? string.Empty, notePath);
    }

    // ── Content fingerprint ──────────────────────────────────────────────────

    /// <summary>
    /// What a person would see differ between two versions: the title and the body,
    /// minus the editor's invisible `^id` block anchors, line-ending style and
    /// trailing whitespace. Frontmatter bookkeeping (pin, colour, tags, foreign
    /// keys) is not content — two versions that differ only there read identically
    /// in the history, so they count as one.
    /// </summary>
    public static string Fingerprint(string title, string body)
    {
        var text = body.Replace("\r\n", "\n").Replace('\r', '\n');
        text = AnchorToken().Replace(text, string.Empty);
        text = TrailingSpace().Replace(text, string.Empty).Trim('\n');
        var bytes = Encoding.UTF8.GetBytes($"{title.Trim()}\n\u0000\n{text}");
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    // Same token BlockResolver/PlainText strip: `^id` at line start or after a space.
    [GeneratedRegex(@"(?<=^|[ \t])\^[A-Za-z0-9][A-Za-z0-9_-]*(?=[ \t]|$)", RegexOptions.Multiline)]
    private static partial Regex AnchorToken();

    [GeneratedRegex(@"[ \t]+$", RegexOptions.Multiline)]
    private static partial Regex TrailingSpace();

    private string? FingerprintOf(string path, bool cache = true)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            if (cache && _fingerprints.TryGetValue(path, out var hit)
                && hit.Length == info.Length && hit.Mtime == info.LastWriteTimeUtc)
                return hit.Hash;

            var note = _storage.Deserialize(File.ReadAllText(path), path);
            var hash = Fingerprint(note.Title, note.Body);
            if (cache) _fingerprints[path] = (info.Length, info.LastWriteTimeUtc, hash);
            return hash;
        }
        catch (Exception ex)
        {
            // Unreadable → never treated as a duplicate of anything; it stays listed.
            _logger.LogDebug(ex, "Could not fingerprint {Path}", path);
            return null;
        }
    }

    // ── Internals ────────────────────────────────────────────────────────────

    private static async Task AtomicCopyAsync(string src, string dest, CancellationToken ct, bool fsyncDest = true)
    {
        if (fsyncDest)
        {
            // Snapshot writes go straight to their final name via a sibling tmp so a
            // crash mid-copy never leaves a 0-byte version.
            var dir = Path.GetDirectoryName(dest) ?? ".";
            var tmp = Path.Combine(dir, $"{Guid.NewGuid():N}.tmp");
            await CopyBytesAsync(src, tmp, ct);
            File.Move(tmp, dest, overwrite: true);
            return;
        }

        await CopyBytesAsync(src, dest, ct);
    }

    private static async Task CopyBytesAsync(string src, string dest, CancellationToken ct)
    {
        var bytes = await File.ReadAllBytesAsync(src, ct);
        await using var fs = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None);
        await fs.WriteAsync(bytes, ct);
        await fs.FlushAsync(ct);
        fs.Flush(flushToDisk: true); // durability before the replace
    }

    private static DateTime TimeOf(string snapshotPath)
        => new(long.Parse(Path.GetFileNameWithoutExtension(snapshotPath)), DateTimeKind.Utc);

    private static string? NewestPath(string noteSnapshotDir)
    {
        if (!Directory.Exists(noteSnapshotDir)) return null;
        long? max = null;
        string? newest = null;
        foreach (var p in Directory.EnumerateFiles(noteSnapshotDir, "*.md"))
            if (long.TryParse(Path.GetFileNameWithoutExtension(p), out var ticks) && (max is null || ticks > max))
            {
                max = ticks;
                newest = p;
            }
        return newest;
    }

    private void Prune(string noteSnapshotDir)
    {
        if (!Directory.Exists(noteSnapshotDir)) return;
        var now = DateTime.UtcNow;
        foreach (var p in Directory.EnumerateFiles(noteSnapshotDir, "*.md"))
        {
            if (!long.TryParse(Path.GetFileNameWithoutExtension(p), out var ticks)) continue;
            var age = now - new DateTime(ticks, DateTimeKind.Utc);
            if (age <= MaxAge || (age <= LabelledMaxAge && File.Exists(Path.ChangeExtension(p, ".label")))) continue;
            try
            {
                File.Delete(p);
                File.Delete(Path.ChangeExtension(p, ".by"));
                File.Delete(Path.ChangeExtension(p, ".label"));
                _fingerprints.TryRemove(p, out _);
            }
            catch (IOException ex) { _logger.LogDebug(ex, "Could not prune snapshot {Path}", p); }
        }
    }
}
