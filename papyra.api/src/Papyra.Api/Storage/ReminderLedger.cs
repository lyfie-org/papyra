using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Papyra.Api.Storage;

public sealed class ReminderState
{
    public int Version { get; set; } = 1;
    public string? DigestDay { get; set; }
    public Dictionary<string, string> Sent { get; set; } = new(StringComparer.Ordinal);
}

public sealed class ReminderLedger(IConfiguration config, IHostEnvironment env)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = false };
    private readonly ConcurrentDictionary<string, ReminderState> _cache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, object> _locks = new(StringComparer.Ordinal);

    public static string FileFor(IConfiguration config, string contentRoot, string userId) =>
        Path.Combine(PapyraPaths.UserDotPapyra(config, contentRoot, userId), "reminders.json");

    public static string Key(string noteId, string text, string due, string kind)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..12].ToLowerInvariant();
        return $"{noteId}|{hash}|{due}|{kind}";
    }

    public T With<T>(string userId, Func<ReminderState, (T Result, bool Save)> work)
    {
        lock (_locks.GetOrAdd(userId, _ => new object()))
        {
            var state = _cache.GetOrAdd(userId, Load);
            var (result, save) = work(state);
            if (save) Save(userId, state);
            return result;
        }
    }

    public void Forget(string userId) => _cache.TryRemove(userId, out _);

    public static void Prune(ReminderState state, DateOnly today, int keepDays)
    {
        var oldest = JournalClock.Format(today.AddDays(-keepDays));
        foreach (var key in state.Sent.Keys.ToList())
        {
            var parts = key.Split('|');
            if (parts.Length >= 3 && string.CompareOrdinal(parts[2], oldest) < 0) state.Sent.Remove(key);
        }
    }

    private ReminderState Load(string userId)
    {
        var path = FileFor(config, env.ContentRootPath, userId);
        if (!File.Exists(path)) return new ReminderState();
        try
        {
            var state = JsonSerializer.Deserialize<ReminderState>(File.ReadAllText(path), Json) ?? new ReminderState();
            state.Sent = new Dictionary<string, string>(state.Sent ?? [], StringComparer.Ordinal);
            return state;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return new ReminderState();
        }
    }

    private void Save(string userId, ReminderState state)
    {
        var path = FileFor(config, env.ContentRootPath, userId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = Path.Combine(Path.GetDirectoryName(path)!, $"{Guid.NewGuid():N}.tmp");
        File.WriteAllText(tmp, JsonSerializer.Serialize(state, Json));
        if (File.Exists(path)) File.Replace(tmp, path, destinationBackupFileName: null);
        else File.Move(tmp, path, overwrite: true);
    }
}
