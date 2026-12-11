using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Papyra.Api.Storage;

public sealed class ClipLedger(IConfiguration config, IHostEnvironment env)
{
    private sealed class Entry
    {
        public string NoteId { get; set; } = string.Empty;
        public List<string> Links { get; set; } = [];
    }

    private sealed class Book
    {
        public int Version { get; set; } = 1;
        public Dictionary<string, Entry> Clips { get; set; } = new(StringComparer.Ordinal);
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = false };
    private readonly Lock _gate = new();

    public static string Key(params string[] parts) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts))))[..32].ToLowerInvariant();

    public string? Find(string userId, string key)
    {
        lock (_gate) return Load(userId).Clips.TryGetValue(key, out var entry) ? entry.NoteId : null;
    }

    public void Add(string userId, string key, string noteId, IEnumerable<string> links)
    {
        lock (_gate)
        {
            var book = Load(userId);
            book.Clips[key] = new Entry { NoteId = noteId, Links = links.Distinct(StringComparer.OrdinalIgnoreCase).ToList() };
            Save(userId, book);
        }
    }

    public IReadOnlySet<string> LinksOf(string userId, string noteId)
    {
        lock (_gate)
            return Load(userId).Clips.Values.Where(e => e.NoteId == noteId).SelectMany(e => e.Links)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private string FileFor(string userId) =>
        Path.Combine(PapyraPaths.UserDotPapyra(config, env.ContentRootPath, userId), "clips.json");

    private Book Load(string userId)
    {
        var path = FileFor(userId);
        if (!File.Exists(path)) return new Book();
        try { return JsonSerializer.Deserialize<Book>(File.ReadAllText(path), Json) ?? new Book(); }
        catch (Exception ex) when (ex is JsonException or IOException) { return new Book(); }
    }

    private void Save(string userId, Book book)
    {
        var path = FileFor(userId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = Path.Combine(Path.GetDirectoryName(path)!, $"{Guid.NewGuid():N}.tmp");
        File.WriteAllText(tmp, JsonSerializer.Serialize(book, Json));
        if (File.Exists(path)) File.Replace(tmp, path, destinationBackupFileName: null);
        else File.Move(tmp, path, overwrite: true);
    }
}
