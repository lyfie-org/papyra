using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.SignalR;
using Papyra.Api.Collab;
using Papyra.Api.Hubs;
using Papyra.Api.Models;

namespace Papyra.Api.Storage;

public interface IClipFetcher
{
    Task<string?> PageAsync(string url, CancellationToken ct);
    Task<byte[]?> FileAsync(string url, int maxBytes, CancellationToken ct);
}

public sealed class PublicClipFetcher(ILogger<PublicClipFetcher> logger) : IClipFetcher
{
    public Task<string?> PageAsync(string url, CancellationToken ct) =>
        Quietly(() => WebArchiverService.FetchHtmlAsync(url, logger, ct), ct);

    public Task<byte[]?> FileAsync(string url, int maxBytes, CancellationToken ct) =>
        Quietly(() => WebArchiverService.FetchBytesAsync(url, maxBytes, logger, ct), ct);

    private static async Task<T?> Quietly<T>(Func<Task<T?>> fetch, CancellationToken ct) where T : class
    {
        try { return await fetch(); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }
}

public sealed record CaptureActor(int Contributor, string Name)
{
    public static readonly CaptureActor Owner = new(0, string.Empty);
}

public sealed record ClipRequest(
    string? Url, string? Title, string? Markdown, string? Selection, IReadOnlyList<string>? Tags,
    string? Collection, string? Note, bool SaveImages, bool Fetch, bool Again = false);

public enum ClipStatus { Saved, Existing, Invalid, TooLarge }

public sealed record ClipResult(ClipStatus Status, string? Id = null, int Images = 0, string? Error = null);

public enum AppendStatus { Ok, NotFound, Locked, Refused }

public sealed class CaptureSink(
    VaultState state, MarkdownStorageService storage, WriteRing writeRing, SearchIndexService search,
    SnapshotService snapshots, NoteBodyWriter writer, NoteWriteLocks writeLocks, VaultObserverOptions vault,
    IConfiguration config, IHostEnvironment env, IHubContext<NotesHub> hub, MediaJobQueue mediaJobs,
    MediaMetaStore mediaMeta, EmbeddingService embeddings, WebhookDispatcherService webhooks, ClipLedger ledger,
    IClipFetcher fetcher, JournalService journal, JournalSettings journalSettings, ILoggerFactory loggers)
{
    public const string DefaultCollection = "Inbox";
    public const int MaxMarkdown = 2_000_000;
    public const int MaxSelection = 200_000;
    public const int MaxNote = 20_000;
    public const int MaxImages = 20;
    public const int MaxImageBytes = 10 * 1024 * 1024;
    public const int MaxImagesTotal = 40 * 1024 * 1024;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    public async Task<ClipResult> ClipAsync(string uid, ClipRequest request, CaptureActor actor, CancellationToken ct)
    {
        if (!ClipText.TryNormalizeUrl(request.Url, out var url))
            return new ClipResult(ClipStatus.Invalid, Error: "url must be a web address that starts with http or https.");
        if (request.Markdown?.Length > MaxMarkdown || request.Selection?.Length > MaxSelection || request.Note?.Length > MaxNote)
            return new ClipResult(ClipStatus.TooLarge, Error: "That clip is too large to save.");

        var collection = string.IsNullOrWhiteSpace(request.Collection) ? DefaultCollection : request.Collection;
        var tags = TagPolicy.Normalize([collection, .. request.Tags ?? []]);
        if (TagPolicy.Validate(tags, 0) is { } badTags) return new ClipResult(ClipStatus.Invalid, Error: badTags);

        var selection = string.IsNullOrWhiteSpace(request.Selection) ? null : request.Selection.Trim();
        var markdown = string.IsNullOrWhiteSpace(request.Markdown) ? null : request.Markdown;
        var linkKey = ClipLedger.Key(url, "link");
        var key = selection is not null ? ClipLedger.Key(url, "selection", selection)
            : markdown is not null || request.Fetch ? ClipLedger.Key(url, "page")
            : linkKey;

        var gate = _gates.GetOrAdd(uid, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (!request.Again && Saved(uid, key) is { } already) return new ClipResult(ClipStatus.Existing, already);

            var title = request.Title;
            if (selection is null && markdown is null && request.Fetch)
            {
                (var fetchedTitle, markdown) = await ReadPageAsync(url, ct);
                if (string.IsNullOrWhiteSpace(title)) title = fetchedTitle;
                if (markdown is null)
                {
                    key = linkKey;
                    if (!request.Again && Saved(uid, key) is { } bare) return new ClipResult(ClipStatus.Existing, bare);
                }
            }

            var body = ClipText.Compose(request.Note, url, selection, markdown);
            var links = WebArchiverService.ExtractUrls(body).ToList();
            var images = 0;
            if (request.SaveImages && selection is null && markdown is not null)
            {
                var saved = await SaveImagesAsync(uid, ClipText.ImageUrls(body), ct);
                images = saved.Count;
                body = ClipText.EmbedImages(body, saved);
            }

            var clipped = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            var note = await CreateNoteAsync(uid, ClipText.Title(title, url), body, tags,
                new Dictionary<string, object?> { ["source"] = url, ["clipped"] = clipped }, actor,
                id => ledger.Add(uid, key, id, links), ct);
            return new ClipResult(ClipStatus.Saved, note.Id, images);
        }
        finally { gate.Release(); }
    }

    public async Task<Note> CreateNoteAsync(
        string uid, string title, string body, List<string> tags, Dictionary<string, object?>? extra, CaptureActor actor,
        Action<string>? beforeWrite, CancellationToken ct, string kind = "note")
    {
        var id = Guid.NewGuid().ToString();
        var note = new Note
        {
            Id = id, Title = title, Body = body, Tags = tags, Updated = DateTime.UtcNow,
            ExtraFrontmatter = extra ?? [], Kind = kind,
        };

        var notesDir = vault.UserNotesDir(uid);
        Directory.CreateDirectory(notesDir);
        beforeWrite?.Invoke(id);

        using (await writeLocks.AcquireAsync(uid, id, ct))
        {
            var fresh = NoteFileNamer.NewPath(notesDir, NoteFileNamer.DesiredBaseName(note), id);
            var path = PathGuard.ResolveAndVerify(notesDir, Path.GetFileName(fresh), loggers.CreateLogger("PathGuard"));
            path = await NoteFileNamer.CreateAsync(Path.GetDirectoryName(path)!, NoteFileNamer.DesiredBaseName(note), note, storage, writeRing, ct);
            state.Upsert(uid, path, note);
            search.IndexNote(uid, note);
            await CreditAsync(uid, id, path, actor, ct);
        }

        mediaJobs.EnqueueNewRefs(uid, null, note.Body);
        embeddings.Enqueue(uid, id, note.Body);
        webhooks.Enqueue(uid, WebhookEvents.NoteCreated, new
        {
            @event = WebhookEvents.NoteCreated, noteId = note.Id, title = note.Title, tags = note.Tags,
            pinned = note.Pinned, occurredAt = note.Updated,
        });
        await hub.Clients.User(uid).SendAsync("NoteUpdated", NoteMetadata.From(note), ct);
        return note;
    }

    public async Task<AppendStatus> AppendAsync(string uid, string noteId, string text, CaptureActor actor, CancellationToken ct)
    {
        var status = await ChangeAsync(uid, noteId, actor, note =>
        {
            var current = note.Body.TrimEnd();
            return current.Length == 0 ? text.Trim() + "\n" : $"{current}\n\n{text.Trim()}\n";
        }, ct);
        if (status == AppendStatus.Ok) mediaJobs.EnqueueNewRefs(uid, null, text);
        return status;
    }

    public Task<AppendStatus> AppendTodoAsync(string uid, string noteId, string item, CaptureActor actor, CancellationToken ct)
    {
        var line = "- [ ] " + string.Join(' ', item.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return ChangeAsync(uid, noteId, actor, note =>
        {
            if (!string.Equals(note.Kind, "todo", StringComparison.OrdinalIgnoreCase)) return null;
            var current = note.Body.TrimEnd();
            if (current.Length == 0) return line + "\n";
            var last = current[(current.LastIndexOf('\n') + 1)..];
            return current + (Checklist.Parse(last).Count > 0 ? "\n" : "\n\n") + line + "\n";
        }, ct);
    }

    public async Task<AppendStatus> AppendToJournalAsync(
        string uid, string text, CaptureActor actor, string? timeZone, bool pinSet, CancellationToken ct)
    {
        if (!journalSettings.IsEnabled(uid)) return AppendStatus.Refused;
        var who = actor.Contributor == 0 ? JournalActor.Owner : new JournalActor(true, actor.Contributor, actor.Name);
        var day = journal.Today(uid, timeZone);
        if (journal.Get(uid, day) is { Secure: true }) return AppendStatus.Locked;
        var result = await journal.AppendAsync(uid, day, text, null, who, timeZone, pinSet, false, ct);
        return result.Status switch
        {
            JournalStatus.Ok or JournalStatus.NoOp => AppendStatus.Ok,
            JournalStatus.Locked or JournalStatus.UnlockRequired => AppendStatus.Locked,
            _ => AppendStatus.Refused,
        };
    }

    private async Task<AppendStatus> ChangeAsync(
        string uid, string noteId, CaptureActor actor, Func<Note, string?> change, CancellationToken ct)
    {
        var status = AppendStatus.Ok;
        var (written, refusal) = await writer.ChangeAsync(uid, noteId, note =>
        {
            if (note.Secure) status = AppendStatus.Locked;
            else if (note.Trashed) status = AppendStatus.NotFound;
            else if (JournalPaths.IsJournal(note) || string.Equals(note.Kind, "inbox", StringComparison.OrdinalIgnoreCase))
                status = AppendStatus.Refused;
            else if (change(note) is { } body) return new NoteEdit(body);
            else status = AppendStatus.Refused;
            return NoteEdit.Keep;
        }, LiveRoomPolicy.Merge, ct);

        if (refusal is not null || written is null) return AppendStatus.NotFound;
        if (status == AppendStatus.Ok && state.PathFor(uid, noteId) is { } path) await CreditAsync(uid, noteId, path, actor, ct, force: true);
        return status;
    }

    private async Task CreditAsync(string uid, string noteId, string path, CaptureActor actor, CancellationToken ct, bool force = false)
    {
        if (actor.Contributor == 0) return;
        var root = PapyraPaths.UserSnapshotsDir(config, env.ContentRootPath, uid);
        var dir = PathGuard.ResolveAndVerify(root, noteId, loggers.CreateLogger("PathGuard"));
        if (await snapshots.CaptureAsync(dir, path, ct, force) is { } version)
            snapshots.SetContributors(dir, version, [actor.Contributor]);
    }

    private string? Saved(string uid, string key)
    {
        if (ledger.Find(uid, key) is not { } id) return null;
        return state.PathFor(uid, id) is { } path && state.TryGet(uid, path, out var note) && note is { Trashed: false } ? id : null;
    }

    private async Task<(string? Title, string? Markdown)> ReadPageAsync(string url, CancellationToken ct)
    {
        var html = await fetcher.PageAsync(url, ct);
        if (html is null) return (null, null);
        var article = new SmartReader.Reader(url, html).GetArticle();
        if (article is null || !article.IsReadable || string.IsNullOrWhiteSpace(article.TextContent)) return (article?.Title, null);
        var paragraphs = article.TextContent.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return (article.Title, string.Join("\n\n", paragraphs));
    }

    private async Task<Dictionary<string, string>> SaveImagesAsync(string uid, IReadOnlyList<string> urls, CancellationToken ct)
    {
        var saved = new Dictionary<string, string>(StringComparer.Ordinal);
        long total = 0;
        foreach (var url in urls.Take(MaxImages))
        {
            var bytes = await fetcher.FileAsync(url, MaxImageBytes, ct);
            if (bytes is null) continue;
            total += bytes.Length;
            if (total > MaxImagesTotal) break;
            var stem = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? Path.GetFileNameWithoutExtension(uri.AbsolutePath) : null;
            if (await SaveImageAsync(uid, bytes, stem, ct) is { } name) saved[url] = name;
        }
        return saved;
    }

    private async Task<string> StoreAsync(string uid, byte[] bytes, string name, CancellationToken ct)
    {
        var mediaDir = PapyraPaths.UserMediaDir(config, env.ContentRootPath, uid);
        Directory.CreateDirectory(mediaDir);
        var dest = PathGuard.ResolveAndVerify(mediaDir, name, loggers.CreateLogger("PathGuard"));
        var tmp = Path.Combine(mediaDir, $"{Guid.NewGuid():N}.tmp");
        await File.WriteAllBytesAsync(tmp, bytes, ct);
        File.Move(tmp, dest);
        mediaMeta.Record(uid, dest, Convert.ToHexStringLower(SHA256.HashData(bytes)), null, hasPoster: false);
        return name;
    }

    public const int MaxAudioBytes = 20 * 1024 * 1024;

    public async Task<string?> SaveAudioAsync(string uid, byte[] bytes, CancellationToken ct)
    {
        if (bytes.Length == 0 || bytes.Length > MaxAudioBytes) return null;
        var sniffed = MediaSniffer.Sniff(bytes.AsSpan(0, Math.Min(bytes.Length, MediaSniffer.HeaderBytes)), "voice");
        return sniffed.Kind == "audio"
            ? await StoreAsync(uid, bytes, $"{AudioTranscriptionService.ChatVoicePrefix}{Guid.NewGuid().ToString("N")[..8]}{sniffed.Extension}", ct)
            : null;
    }

    public async Task<string?> SaveImageAsync(string uid, byte[] bytes, string? stem, CancellationToken ct)
    {
        if (bytes.Length == 0 || bytes.Length > MaxImageBytes) return null;
        var sniffed = MediaSniffer.Sniff(bytes.AsSpan(0, Math.Min(bytes.Length, MediaSniffer.HeaderBytes)), "clip");
        if (sniffed.Kind is not ("image" or "gif") || sniffed.Extension == ".svg") return null;

        var slug = NoteFileNamer.Slug(stem);
        if (slug.Length == 0) slug = "clip";
        if (slug.Length > 48) slug = slug[..48].TrimEnd('-');
        return await StoreAsync(uid, bytes, $"{slug}-{Guid.NewGuid().ToString("N")[..6]}{sniffed.Extension}", ct);
    }
}
