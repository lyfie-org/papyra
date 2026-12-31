using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Papyra.Api.Collab;
using Papyra.Api.Data;
using Papyra.Api.Models;
using Papyra.Api.Storage.Channels;

namespace Papyra.Api.Storage.Capture;

public sealed record CaptureMessage(
    int UserId, string Channel, string? Text, Func<CancellationToken, Task<byte[]?>>? Photo = null, string? PhotoName = null,
    bool Unsupported = false, Func<CancellationToken, Task<byte[]?>>? Voice = null);

public sealed record CaptureReply(string Text, string? UndoId = null);

public static class CaptureCopy
{
    public const string Off = "Capture is off for this chat. Turn it on in Papyra → Settings → Notifications.";
    public const string Busy = "That’s a lot at once. Give it a minute.";
    public const string Failed = "Something went wrong, so nothing was saved.";
    public const string Unknown = "I don’t know that command. Send /help.";
    public const string JournalAdded = "Added to today’s journal.";
    public const string JournalLocked = "Today is locked. Unlock it in Papyra.";
    public const string JournalOff = "Your journal is switched off.";
    public const string InboxAdded = "Added to your Chat inbox.";
    public const string InboxLocked = "Your Chat inbox is locked. Unlock it in Papyra.";
    public const string TodoLocked = "That to-do list is locked. Unlock it in Papyra.";
    public const string NoteSaved = "Saved as a new note.";
    public const string Clipped = "Clipped.";
    public const string AlreadyClipped = "Already saved.";
    public const string LinkFailed = "I couldn’t save that link.";
    public const string PhotoFailed = "I couldn’t save that picture.";
    public const string Unsupported = "I can’t save that kind of message yet.";
    public const string VoiceInbox = "Voice note added to your Chat inbox.";
    public const string VoiceJournal = "Voice note added to today’s journal.";
    public const string VoiceWritingOut = " I’ll write it out.";
    public const string VoiceFailed = "I couldn’t save that recording.";
    public const string Undone = "Undone.";
    public const string TooLate = "It’s too late to undo that.";
    public const string AlreadyUndone = "Already undone.";
    public const string Changed = "It changed since, so I left it as it is.";

    public const string Help =
        "Send me anything and I’ll save it to Papyra.\n"
        + "/todo call the bank friday 9am\n"
        + "/journal what happened today\n"
        + "/note an idea worth keeping\n"
        + "A link on its own line is clipped.\n"
        + "A picture or a voice message is kept.\n"
        + "/today shows what’s due.";

    public static string Missing(string command) => $"Put the words after {command}, like “{command} buy milk”.";
}

public sealed class CaptureRouter(
    IServiceScopeFactory scopes, CaptureSink sink, CaptureSettingsStore settings, CaptureHistory history,
    TodoDueIndex due, JournalService journal, JournalSettings journalSettings, VaultState state, NoteBodyWriter writer,
    MarkdownStorageService storage, WriteRing writeRing, SearchIndexService search, EmbeddingService embeddings,
    ICollabEngine collab, NoteWriteLocks writeLocks, TimeProvider clock, AudioTranscriptionService transcription,
    MediaTextStore texts, ILogger<CaptureRouter> logger)
{
    public static readonly TimeSpan UndoWindow = TimeSpan.FromMinutes(10);
    public const int MessagesPerMinute = 20;
    public const int MaxTextLength = 20_000;
    public const string InboxTitle = "Chat inbox";
    public const string TodoTitle = "Chat to-dos";

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (Queue<DateTimeOffset> Times, bool Told)> _recent = new(StringComparer.Ordinal);

    private sealed record Sender(string Uid, string Channel, string? TimeZone, bool PinSet, bool Titles, DateOnly Today, CaptureActor Actor);

    public async Task<CaptureReply?> HandleAsync(CaptureMessage message, CancellationToken ct)
    {
        if (!CaptureSources.All.Contains(message.Channel)) return null;
        if (await SenderAsync(message.UserId, message.Channel, ct) is not { } sender) return null;

        switch (Allow($"{sender.Uid}:{sender.Channel}"))
        {
            case false: return new CaptureReply(CaptureCopy.Busy);
            case null: return null;
        }
        var channel = settings.Read(sender.Uid).For(sender.Channel);
        if (!channel.Accept) return new CaptureReply(CaptureCopy.Off);

        var text = message.Text is { Length: > MaxTextLength } longer ? longer[..MaxTextLength] : message.Text;
        try
        {
            if (message.Photo is { } photo) return await PhotoAsync(sender, channel, photo, message.PhotoName, text, ct);
            if (message.Voice is { } voice) return await VoiceAsync(sender, channel, voice, text, ct);
            if (message.Unsupported) return new CaptureReply(CaptureCopy.Unsupported);

            var command = CaptureCommand.Parse(text, sender.Today);
            return command.Kind switch
            {
                CommandKind.Empty => null,
                CommandKind.Help => new CaptureReply(CaptureCopy.Help),
                CommandKind.Unknown => new CaptureReply(CaptureCopy.Unknown),
                CommandKind.Missing => new CaptureReply(CaptureCopy.Missing(command.Text)),
                CommandKind.Today => Today(sender),
                CommandKind.Todo => await TodoAsync(sender, command, ct),
                CommandKind.Journal => await JournalAsync(sender, command.Text, CaptureCopy.JournalAdded, ct),
                CommandKind.Note => await NoteAsync(sender, command.Text, ct),
                CommandKind.Link => await LinkAsync(sender, command, ct),
                _ => channel.Target switch
                {
                    CaptureTargets.Journal => await JournalAsync(sender, command.Text, CaptureCopy.JournalAdded, ct),
                    CaptureTargets.Todo => await TodoAsync(sender, CaptureCommand.Todo(command.Text, sender.Today), ct),
                    _ => await InboxAsync(sender, command.Text, CaptureCopy.InboxAdded, ct),
                },
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "A captured message could not be saved for {User}", sender.Uid);
            return new CaptureReply(CaptureCopy.Failed);
        }
    }

    public async Task<CaptureReply?> UndoAsync(int userId, string channel, string undoId, CancellationToken ct)
    {
        if (!CaptureSources.All.Contains(channel)) return null;
        if (await SenderAsync(userId, channel, ct) is not { } sender) return null;

        var gate = _gates.GetOrAdd(sender.Uid, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (history.Find(sender.Uid, undoId) is not { } entry || entry.Channel != channel) return new CaptureReply(CaptureCopy.TooLate);
            if (entry.Undone) return new CaptureReply(CaptureCopy.AlreadyUndone);
            if (clock.GetUtcNow().UtcDateTime - entry.At > UndoWindow) return new CaptureReply(CaptureCopy.TooLate);

            var reply = entry.Kind switch
            {
                CaptureKinds.Journal => await UndoJournalAsync(sender, entry, ct),
                CaptureKinds.Note => await UndoNoteAsync(sender, entry, ct),
                _ => await UndoAppendAsync(sender, entry, ct),
            };
            if (reply.Text == CaptureCopy.Undone) history.MarkUndone(sender.Uid, entry.Id);
            return reply;
        }
        finally { gate.Release(); }
    }

    private async Task<Sender?> SenderAsync(int userId, string channel, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null || user.DisabledUtc is not null || user.DeletionScheduledUtc is not null) return null;
        var titles = await db.ChannelDestinations.AnyAsync(
            d => d.UserId == userId && d.Channel == channel && d.Verified && d.PrivacyTier == ChannelPrivacy.Titles, ct);
        var uid = userId.ToString(CultureInfo.InvariantCulture);
        return new Sender(uid, channel, user.TimeZone, !string.IsNullOrEmpty(user.VaultPinHash), titles,
            journal.Today(uid, user.TimeZone), CaptureSources.ActorFor(channel));
    }

    private bool? Allow(string key)
    {
        var now = clock.GetUtcNow();
        var entry = _recent.GetOrAdd(key, _ => (new Queue<DateTimeOffset>(), false));
        lock (entry.Times)
        {
            while (entry.Times.Count > 0 && now - entry.Times.Peek() >= TimeSpan.FromMinutes(1)) entry.Times.Dequeue();
            if (entry.Times.Count < MessagesPerMinute)
            {
                entry.Times.Enqueue(now);
                _recent[key] = (entry.Times, false);
                return true;
            }
            var told = _recent[key].Told;
            _recent[key] = (entry.Times, true);
            return told ? null : false;
        }
    }

    private CaptureReply Today(Sender sender)
    {
        var today = JournalClock.Format(sender.Today);
        var open = due.ForUser(sender.Uid);
        var dueToday = open.Where(i => i.Due == today).ToList();
        var overdue = open.Where(i => string.CompareOrdinal(i.Due, today) < 0).ToList();

        var lines = new List<string>
        {
            dueToday.Count == 0 && overdue.Count == 0
                ? "Nothing is due today."
                : $"{dueToday.Count} due today, {overdue.Count} overdue.",
        };
        if (sender.Titles)
        {
            var lists = dueToday.Concat(overdue).Select(i => i.Title.Trim()).Where(t => t.Length > 0).Distinct().Take(5).ToList();
            if (lists.Count > 0) lines.Add("In " + string.Join(", ", lists.Select(t => $"“{t}”")) + ".");
        }
        if (journalSettings.IsEnabled(sender.Uid))
        {
            var entry = journal.Get(sender.Uid, sender.Today);
            lines.Add(entry is { Secure: true } ? "Today’s journal is locked."
                : entry is not null && JournalService.Counts(entry) ? "You’ve written in your journal today."
                : "Today’s journal page is still blank.");
        }
        return new CaptureReply(string.Join('\n', lines));
    }

    private async Task<CaptureReply> TodoAsync(Sender sender, CaptureCommand command, CancellationToken ct)
    {
        var listId = await TodoListAsync(sender, ct);
        var line = command.TodoLine();
        var status = await sink.AppendTodoAsync(sender.Uid, listId, line, sender.Actor, ct);
        if (status == AppendStatus.Locked) return new CaptureReply(CaptureCopy.TodoLocked);
        if (status != AppendStatus.Ok) return new CaptureReply(CaptureCopy.Failed);

        var list = sender.Titles && NoteOf(sender.Uid, listId) is { Title.Length: > 0 } note ? $"“{note.Title}”" : "your to-do list";
        var when = command.Due is null ? string.Empty
            : ", due " + DateOnly.ParseExact(command.Due, "yyyy-MM-dd", CultureInfo.InvariantCulture).ToString("ddd d MMM", CultureInfo.InvariantCulture)
              + (command.Time is null ? string.Empty : $" {command.Time}");
        var added = "- [ ] " + string.Join(' ', line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return Remember(sender, CaptureKinds.Append, listId, null, added, CapturePlaces.Todo, $"Added to {list}{when}.");
    }

    private async Task<CaptureReply> InboxAsync(Sender sender, string text, string said, CancellationToken ct)
    {
        var inboxId = await InboxNoteAsync(sender, ct);
        var status = await sink.AppendAsync(sender.Uid, inboxId, text, sender.Actor, ct);
        return status switch
        {
            AppendStatus.Ok => Remember(sender, CaptureKinds.Append, inboxId, null, text.Trim(), CapturePlaces.Inbox, said),
            AppendStatus.Locked => new CaptureReply(CaptureCopy.InboxLocked),
            _ => new CaptureReply(CaptureCopy.Failed),
        };
    }

    private async Task<CaptureReply> JournalAsync(Sender sender, string text, string said, CancellationToken ct)
    {
        var status = await sink.AppendToJournalAsync(sender.Uid, text, sender.Actor, sender.TimeZone, sender.PinSet, ct);
        return status switch
        {
            AppendStatus.Ok => Remember(sender, CaptureKinds.Journal, null, JournalClock.Format(sender.Today), text.Trim(), CapturePlaces.Journal, said),
            AppendStatus.Locked => new CaptureReply(CaptureCopy.JournalLocked),
            _ => new CaptureReply(journalSettings.IsEnabled(sender.Uid) ? CaptureCopy.Failed : CaptureCopy.JournalOff),
        };
    }

    private async Task<CaptureReply> NoteAsync(Sender sender, string text, CancellationToken ct)
    {
        var first = text.Split('\n')[0].Trim();
        var title = first.Length > 80 ? first[..79].TrimEnd() + "…" : first;
        var body = title == text.Trim() ? string.Empty : text.Trim() + "\n";
        var note = await sink.CreateNoteAsync(sender.Uid, title, body, [CaptureSink.DefaultCollection], null, sender.Actor, null, ct);
        return Remember(sender, CaptureKinds.Note, note.Id, null, body, CapturePlaces.Note, CaptureCopy.NoteSaved);
    }

    private async Task<CaptureReply> LinkAsync(Sender sender, CaptureCommand command, CancellationToken ct)
    {
        var result = await sink.ClipAsync(sender.Uid,
            new ClipRequest(command.Url, null, null, null, null, null, command.Text, false, true), sender.Actor, ct);
        if (result.Status == ClipStatus.Existing) return new CaptureReply(CaptureCopy.AlreadyClipped);
        if (result.Status != ClipStatus.Saved || result.Id is null) return new CaptureReply(CaptureCopy.LinkFailed);
        return Remember(sender, CaptureKinds.Note, result.Id, null, NoteOf(sender.Uid, result.Id)?.Body ?? string.Empty, CapturePlaces.Clip, CaptureCopy.Clipped);
    }

    private async Task<CaptureReply> PhotoAsync(
        Sender sender, ChannelCapture channel, Func<CancellationToken, Task<byte[]?>> photo, string? name, string? caption,
        CancellationToken ct)
    {
        var journalTarget = channel.Target == CaptureTargets.Journal;
        if (journalTarget && !journalSettings.IsEnabled(sender.Uid)) return new CaptureReply(CaptureCopy.JournalOff);
        if (journalTarget && journal.Get(sender.Uid, sender.Today) is { Secure: true }) return new CaptureReply(CaptureCopy.JournalLocked);

        var bytes = await photo(ct);
        var saved = bytes is null ? null
            : await sink.SaveImageAsync(sender.Uid, bytes, Path.GetFileNameWithoutExtension(name ?? "photo"), ct);
        if (saved is null) return new CaptureReply(CaptureCopy.PhotoFailed);
        var block = string.IsNullOrWhiteSpace(caption) ? $"![[{saved}]]" : $"![[{saved}]]\n\n{caption.Trim()}";
        return journalTarget
            ? await JournalAsync(sender, block, CaptureCopy.JournalAdded, ct)
            : await InboxAsync(sender, block, "Picture added to your Chat inbox.", ct);
    }

    private async Task<CaptureReply> VoiceAsync(
        Sender sender, ChannelCapture channel, Func<CancellationToken, Task<byte[]?>> voice, string? caption, CancellationToken ct)
    {
        var journalTarget = channel.Target == CaptureTargets.Journal;
        if (journalTarget && !journalSettings.IsEnabled(sender.Uid)) return new CaptureReply(CaptureCopy.JournalOff);
        if (journalTarget && journal.Get(sender.Uid, sender.Today) is { Secure: true }) return new CaptureReply(CaptureCopy.JournalLocked);

        var bytes = await voice(ct);
        var saved = bytes is null ? null : await sink.SaveAudioAsync(sender.Uid, bytes, ct);
        if (saved is null) return new CaptureReply(CaptureCopy.VoiceFailed);
        var more = transcription.Takes(sender.Uid, saved, asked: false) ? CaptureCopy.VoiceWritingOut : string.Empty;
        var block = string.IsNullOrWhiteSpace(caption) ? $"![[{saved}]]" : $"{caption.Trim()}\n\n![[{saved}]]";
        return journalTarget
            ? await JournalAsync(sender, block, CaptureCopy.VoiceJournal + more, ct)
            : await InboxAsync(sender, block, CaptureCopy.VoiceInbox + more, ct);
    }

    private static readonly Regex ChatRecording = new($@"!\[\[({AudioTranscriptionService.ChatVoicePrefix}[^\]]+)\]\]", RegexOptions.Compiled);

    private string? WithoutCapture(string uid, string body, string added)
    {
        if (CaptureUndo.Remove(body, added) is not { } next) return null;
        if (ChatRecording.Match(added) is not { Success: true } recording
            || texts.Read(uid, recording.Groups[1].Value, MediaTextStore.Transcript) is not { Length: > 0 } words) return next;
        foreach (var line in new[] { AudioTranscriptionService.NoteQuote(words), AudioTranscriptionService.DayLine(words) })
            next = CaptureUndo.Remove(next, line) ?? next;
        return next;
    }

    private async Task<string> InboxNoteAsync(Sender sender, CancellationToken ct)
    {
        var gate = _gates.GetOrAdd(sender.Uid, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (settings.Read(sender.Uid).InboxNoteId is { } id && NoteOf(sender.Uid, id) is { Trashed: false }) return id;
            var note = await sink.CreateNoteAsync(sender.Uid, InboxTitle, string.Empty, [CaptureSink.DefaultCollection], null, sender.Actor, null, ct);
            settings.SetInboxNote(sender.Uid, note.Id);
            return note.Id;
        }
        finally { gate.Release(); }
    }

    private async Task<string> TodoListAsync(Sender sender, CancellationToken ct)
    {
        var gate = _gates.GetOrAdd(sender.Uid, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var config = settings.Read(sender.Uid);
            foreach (var id in new[] { config.For(sender.Channel).TodoNoteId, config.ChatListNoteId })
                if (id is not null && NoteOf(sender.Uid, id) is { Trashed: false, Archived: false, Kind: "todo" }) return id;

            var note = await sink.CreateNoteAsync(sender.Uid, TodoTitle, string.Empty, [CaptureSink.DefaultCollection], null, sender.Actor, null, ct, kind: "todo");
            settings.SetChatList(sender.Uid, note.Id);
            return note.Id;
        }
        finally { gate.Release(); }
    }

    private Note? NoteOf(string uid, string id) =>
        state.PathFor(uid, id) is { } path && state.TryGet(uid, path, out var note) ? note : null;

    private CaptureReply Remember(Sender sender, string kind, string? noteId, string? day, string added, string where, string said)
    {
        var id = Guid.NewGuid().ToString("N")[..12];
        history.Add(sender.Uid, new CaptureEntry(id, sender.Channel, clock.GetUtcNow().UtcDateTime, kind, noteId, day, added, where));
        return new CaptureReply(said, id);
    }

    private async Task<CaptureReply> UndoAppendAsync(Sender sender, CaptureEntry entry, CancellationToken ct)
    {
        var outcome = CaptureCopy.Changed;
        var (_, refusal) = await writer.ChangeAsync(sender.Uid, entry.NoteId ?? string.Empty, note =>
        {
            if (note.Secure) outcome = CaptureCopy.TodoLocked;
            else if (!note.Trashed && WithoutCapture(sender.Uid, note.Body, entry.Added) is { } body)
            {
                outcome = CaptureCopy.Undone;
                return new NoteEdit(body);
            }
            return NoteEdit.Keep;
        }, LiveRoomPolicy.Merge, ct);
        if (refusal is not null) return new CaptureReply(CaptureCopy.Changed);
        return new CaptureReply(outcome == CaptureCopy.TodoLocked && entry.Where == CapturePlaces.Inbox ? CaptureCopy.InboxLocked : outcome);
    }

    private async Task<CaptureReply> UndoJournalAsync(Sender sender, CaptureEntry entry, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(entry.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return new CaptureReply(CaptureCopy.Changed);
        if (journal.Get(sender.Uid, day) is not { } current) return new CaptureReply(CaptureCopy.Changed);
        if (current.Secure) return new CaptureReply(CaptureCopy.JournalLocked);

        var removed = false;
        var write = new JournalWrite
        {
            ForceSnapshot = true,
            Transform = body =>
            {
                if (WithoutCapture(sender.Uid, body, entry.Added) is not { } next) return body;
                removed = true;
                return next;
            },
        };
        var result = await journal.WriteAsync(sender.Uid, day, write,
            new JournalActor(true, sender.Actor.Contributor, sender.Actor.Name), sender.TimeZone, sender.PinSet, false, ct);
        return new CaptureReply(removed && result.Status is JournalStatus.Ok or JournalStatus.NoOp ? CaptureCopy.Undone : CaptureCopy.Changed);
    }

    private async Task<CaptureReply> UndoNoteAsync(Sender sender, CaptureEntry entry, CancellationToken ct)
    {
        var id = entry.NoteId ?? string.Empty;
        if (state.PathFor(sender.Uid, id) is null) return new CaptureReply(CaptureCopy.Changed);
        await collab.CloseAsync(sender.Uid, id, flush: true, ct);
        using var writeLock = await writeLocks.AcquireAsync(sender.Uid, id, ct);
        if (state.PathFor(sender.Uid, id) is not { } path) return new CaptureReply(CaptureCopy.Changed);
        var note = await storage.ReadAsync(path, ct);
        if (note is null || note.Secure || note.Trashed || note.Body.Trim() != entry.Added.Trim()) return new CaptureReply(CaptureCopy.Changed);

        note.Trashed = true;
        note.TrashedAt = clock.GetUtcNow().UtcDateTime;
        writeRing.Mark(path);
        await storage.WriteAsync(path, note, ct);
        state.Upsert(sender.Uid, path, note);
        search.RemoveNote(sender.Uid, id);
        await embeddings.RemoveNoteAsync(sender.Uid, id, ct);
        return new CaptureReply(CaptureCopy.Undone);
    }
}
