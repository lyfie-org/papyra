namespace Papyra.Api.Storage.Speech;

public static class SpeechKeys
{
    public const string Engine = "transcription.engine";
    public const string Url = "transcription.external.url";
    public const string Key = "transcription.external.key";
    public const string Model = "transcription.external.model";
    public const string Metered = "transcription.external.metered";
    public const string CapMinutes = "transcription.external.capMinutes";
}

public static class SpeechEngines
{
    public const string Off = "off";
    public const string Local = "local";
    public const string External = "external";

    public static string? Parse(string? value) => value is Off or Local or External ? value : null;
}

public sealed record ExternalEndpoint(string Url, string? Key, string Model)
{
    public string Host => new Uri(Url).Authority;

    public Uri Target => new(Url.EndsWith("/audio/transcriptions", StringComparison.OrdinalIgnoreCase)
        ? Url
        : Url.TrimEnd('/') + "/audio/transcriptions");

    public override string ToString() => $"transcription endpoint at {Host}";
}

public sealed class SpeechSettings(InstanceConfigStore config, IConfiguration app)
{
    public const string ExternalFeatureKey = "Features:ExternalTranscription";

    public bool ExternalAvailable => app.GetValue<bool>(ExternalFeatureKey);

    public string Engine
    {
        get
        {
            var engine = SpeechEngines.Parse(config.Get(SpeechKeys.Engine)) ?? SpeechEngines.Local;
            return engine == SpeechEngines.External && !ExternalAvailable ? SpeechEngines.Off : engine;
        }
    }

    public ExternalEndpoint? External =>
        config.Get(SpeechKeys.Url) is { Length: > 0 } url && Uri.TryCreate(url, UriKind.Absolute, out _)
        && config.Get(SpeechKeys.Model) is { Length: > 0 } model
            ? new ExternalEndpoint(url, config.Get(SpeechKeys.Key) is { Length: > 0 } key ? key : null, model)
            : null;

    public bool Metered => config.GetBool(SpeechKeys.Metered);

    public int CapMinutes => int.TryParse(config.Get(SpeechKeys.CapMinutes), out var cap) && cap > 0 ? cap : 0;

    public int? Cap => Engine == SpeechEngines.External && Metered && CapMinutes > 0 ? CapMinutes : null;

    public Task EnsureLoadedAsync(CancellationToken ct) => config.EnsureLoadedAsync(ct);
}
