using System.Globalization;
using System.Text.Json;

namespace Papyra.Api.Storage;

public sealed record TodoPrefs
{
    public const string DefaultDigestTime = "08:00";

    public string DigestTime { get; init; } = DefaultDigestTime;
}

public sealed class TodoSettings(IConfiguration config, IHostEnvironment env)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = false };

    public static string FileFor(IConfiguration config, string contentRoot, string userId) =>
        Path.Combine(PapyraPaths.UserDotPapyra(config, contentRoot, userId), "todo.json");

    public static bool TryTime(string? value, out string normalised)
    {
        var ok = TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t);
        normalised = ok ? t.ToString("HH:mm", CultureInfo.InvariantCulture) : TodoPrefs.DefaultDigestTime;
        return ok;
    }

    public TodoPrefs Read(string userId)
    {
        var path = FileFor(config, env.ContentRootPath, userId);
        if (!File.Exists(path)) return new TodoPrefs();
        try
        {
            var prefs = JsonSerializer.Deserialize<TodoPrefs>(File.ReadAllText(path), Json) ?? new TodoPrefs();
            TryTime(prefs.DigestTime, out var time);
            return prefs with { DigestTime = time };
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return new TodoPrefs();
        }
    }

    public TodoPrefs Write(string userId, TodoPrefs prefs)
    {
        TryTime(prefs.DigestTime, out var time);
        prefs = prefs with { DigestTime = time };
        var path = FileFor(config, env.ContentRootPath, userId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = Path.Combine(Path.GetDirectoryName(path)!, $"{Guid.NewGuid():N}.tmp");
        File.WriteAllText(tmp, JsonSerializer.Serialize(prefs, Json));
        if (File.Exists(path)) File.Replace(tmp, path, destinationBackupFileName: null);
        else File.Move(tmp, path, overwrite: true);
        return prefs;
    }
}
