using System.Globalization;
using Papyra.Api.Storage.Capture;

namespace Papyra.Api.Storage.Speech;

public sealed record SpeechPrefs
{
    public bool WriteOut { get; init; } = true;
    public bool AddAutomatically { get; init; }
    public string? AgreedHost { get; init; }
    public DateTime? AgreedAt { get; init; }
}

public sealed record SpeechUsage
{
    public Dictionary<string, double> Seconds { get; init; } = new(StringComparer.Ordinal);
}

public sealed class SpeechPrefsStore(IConfiguration config, IHostEnvironment env)
    : UserJsonFile<SpeechPrefs>(config, env, "speech.json")
{
    public SpeechPrefs Read(string userId) => ReadFile(userId);

    public SpeechPrefs Update(string userId, Func<SpeechPrefs, SpeechPrefs> change) => Change(userId, change);
}

public sealed class SpeechUsageStore(IConfiguration config, IHostEnvironment env)
    : UserJsonFile<SpeechUsage>(config, env, "speech-usage.json")
{
    private const int MonthsKept = 13;

    public static string Month(DateTimeOffset now, string? timeZone)
    {
        var zone = TimeZoneInfo.Utc;
        if (!string.IsNullOrWhiteSpace(timeZone) && TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out var found)) zone = found;
        return TimeZoneInfo.ConvertTime(now, zone).ToString("yyyy-MM", CultureInfo.InvariantCulture);
    }

    public double Used(string userId, string month) => ReadFile(userId).Seconds.GetValueOrDefault(month);

    public void Add(string userId, string month, double seconds) => Change(userId, usage =>
    {
        var next = new Dictionary<string, double>(usage.Seconds, StringComparer.Ordinal);
        next[month] = next.GetValueOrDefault(month) + seconds;
        foreach (var old in next.Keys.Order(StringComparer.Ordinal).SkipLast(MonthsKept).ToList()) next.Remove(old);
        return new SpeechUsage { Seconds = next };
    });
}
