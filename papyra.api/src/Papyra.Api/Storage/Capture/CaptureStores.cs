using System.Text.Json;

namespace Papyra.Api.Storage.Capture;

public static class CaptureTargets
{
    public const string Inbox = "inbox";
    public const string Journal = "journal";
    public const string Todo = "todo";

    public static string Normalize(string? value) => value is Journal or Todo ? value : Inbox;
}

public sealed record ChannelCapture
{
    public bool Accept { get; init; }
    public string Target { get; init; } = CaptureTargets.Inbox;
    public string? TodoNoteId { get; init; }
}

public sealed record CaptureConfig
{
    public string? InboxNoteId { get; init; }
    public string? ChatListNoteId { get; init; }
    public string? NtfyCursor { get; init; }
    public List<string> NtfySeen { get; init; } = [];
    public Dictionary<string, ChannelCapture> Channels { get; init; } = new(StringComparer.Ordinal);

    public ChannelCapture For(string channel) => Channels.TryGetValue(channel, out var c) ? c : new ChannelCapture();
}

public static class CapturePlaces
{
    public const string Inbox = "inbox";
    public const string Todo = "todo";
    public const string Journal = "journal";
    public const string Note = "note";
    public const string Clip = "clip";
}

public sealed record CaptureEntry(
    string Id, string Channel, DateTime At, string Kind, string? NoteId, string? Day, string Added, string Where, bool Undone = false);

public static class CaptureKinds
{
    public const string Append = "append";
    public const string Journal = "journal";
    public const string Note = "note";
}

public abstract class UserJsonFile<T>(IConfiguration config, IHostEnvironment env, string fileName) where T : new()
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = false };
    private readonly Lock _gate = new();

    protected T ReadFile(string userId)
    {
        lock (_gate) return Load(userId);
    }

    protected T Change(string userId, Func<T, T> change)
    {
        lock (_gate)
        {
            var next = change(Load(userId));
            var path = PathFor(userId);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = Path.Combine(Path.GetDirectoryName(path)!, $"{Guid.NewGuid():N}.tmp");
            File.WriteAllText(tmp, JsonSerializer.Serialize(next, Json));
            if (File.Exists(path)) File.Replace(tmp, path, destinationBackupFileName: null);
            else File.Move(tmp, path, overwrite: true);
            return next;
        }
    }

    private string PathFor(string userId) => Path.Combine(PapyraPaths.UserDotPapyra(config, env.ContentRootPath, userId), fileName);

    private T Load(string userId)
    {
        var path = PathFor(userId);
        if (!File.Exists(path)) return new T();
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) ?? new T(); }
        catch (Exception ex) when (ex is JsonException or IOException) { return new T(); }
    }
}

public sealed class CaptureSettingsStore(IConfiguration config, IHostEnvironment env)
    : UserJsonFile<CaptureConfig>(config, env, "capture.json")
{
    public CaptureConfig Read(string userId) => ReadFile(userId);

    public CaptureConfig SetChannel(string userId, string channel, ChannelCapture settings) =>
        Change(userId, c =>
        {
            var channels = new Dictionary<string, ChannelCapture>(c.Channels, StringComparer.Ordinal)
            {
                [channel] = settings with { Target = CaptureTargets.Normalize(settings.Target) },
            };
            return c with { Channels = channels };
        });

    public void SetInboxNote(string userId, string noteId) => Change(userId, c => c with { InboxNoteId = noteId });

    public void SetChatList(string userId, string noteId) => Change(userId, c => c with { ChatListNoteId = noteId });

    public void SetNtfyCursor(string userId, string? cursor) =>
        Change(userId, c => c with { NtfyCursor = cursor, NtfySeen = cursor is null ? [] : c.NtfySeen });

    public void MarkNtfyHandled(string userId, string messageId) =>
        Change(userId, c => c with { NtfyCursor = messageId, NtfySeen = [.. c.NtfySeen.TakeLast(99), messageId] });
}

public sealed class CaptureLog
{
    public List<CaptureEntry> Entries { get; set; } = [];
}

public sealed class CaptureHistory(IConfiguration config, IHostEnvironment env)
    : UserJsonFile<CaptureLog>(config, env, "captures.json")
{
    public const int Kept = 50;

    public void Add(string userId, CaptureEntry entry) =>
        Change(userId, log =>
        {
            log.Entries.Insert(0, entry);
            if (log.Entries.Count > Kept) log.Entries.RemoveRange(Kept, log.Entries.Count - Kept);
            return log;
        });

    public CaptureEntry? Find(string userId, string id) => ReadFile(userId).Entries.FirstOrDefault(e => e.Id == id);

    public IReadOnlyList<CaptureEntry> Recent(string userId, string? channel = null, int count = 10) =>
        ReadFile(userId).Entries.Where(e => channel is null || e.Channel == channel).Take(count).ToList();

    public void MarkUndone(string userId, string id) =>
        Change(userId, log =>
        {
            var at = log.Entries.FindIndex(e => e.Id == id);
            if (at >= 0) log.Entries[at] = log.Entries[at] with { Undone = true };
            return log;
        });
}
