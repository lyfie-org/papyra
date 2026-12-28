using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Papyra.Api.Data;
using Papyra.Api.Storage;
using Papyra.Api.Storage.Speech;

namespace Papyra.Api.Features;

public sealed record SpeechDownloadWrite(string? Model);
public sealed record SpeechMineWrite(bool? WriteOut, bool? AddAutomatically, string? Host);
public sealed record SpeechAdminWrite(
    string? Engine, string? Url, string? Key, string? Model, bool? Metered, int? CapMinutes, bool? AllowHost);

public static class TranscriptionEndpoints
{
    public const string DictateRateLimit = "dictate";
    public const int MaxDictationBytes = 2 * 1024 * 1024;

    public static void MapTranscription(this WebApplication app)
    {
        var group = app.MapGroup("/api/transcription").RequireAuthorization().WithTags("Transcription");
        group.MapGet("/", Get).WithSummary("Whether voice notes are written out, by what, and my own choices");
        group.MapPost("/dictate", Dictate).WithSummary("Turn a short recording into words without keeping it")
            .RequireRateLimiting(DictateRateLimit);
        group.MapPut("/me", PutMine).WithSummary("Whether my recordings are written out, and added to the journal day");

        var admin = app.MapGroup("/api/admin/transcription").RequireAuthorization(p => p.RequireRole("Admin")).WithTags("Admin");
        admin.AddEndpointFilter(RefuseKeys);
        admin.MapGet("/", AdminGet).WithSummary("Which transcription engine is used");
        admin.MapPut("/", AdminPut).WithSummary("Choose the engine and set up an external endpoint");
        admin.MapPost("/test", AdminTest).WithSummary("Send a two-second clip to the endpoint");

        var manage = group.MapGroup(string.Empty).RequireAuthorization(p => p.RequireRole("Admin"));
        manage.AddEndpointFilter(RefuseKeys);

        manage.MapPost("/download", (SpeechDownloadWrite body, SpeechModelService speech) => speech.Start(body.Model) switch
        {
            SpeechStart.Started => Results.Accepted(),
            SpeechStart.Unknown => Results.BadRequest(new { error = "That isn't a model Papyra knows." }),
            SpeechStart.Managed => Managed(),
            _ => Results.Conflict(new { code = "busy", error = "A speech model is already being set up." }),
        }).WithSummary("Download a speech model and switch transcription on");

        manage.MapDelete("/download", async (SpeechModelService speech) =>
            await speech.CancelAsync() ? Results.NoContent() : Results.NotFound())
            .WithSummary("Stop the download");

        manage.MapDelete("/", async (SpeechModelService speech) =>
            await speech.RemoveAsync() ? Results.NoContent() : Managed())
            .WithSummary("Remove the speech model and switch transcription off");
    }

    private static async ValueTask<object?> RefuseKeys(EndpointFilterInvocationContext context, EndpointFilterDelegate next) =>
        IsApiKey(context.HttpContext.User)
            ? Results.Json(new { error = "Use the app, not an API key." }, statusCode: StatusCodes.Status403Forbidden)
            : await next(context);

    private static async Task<IResult> Get(
        ClaimsPrincipal user, SpeechModelService speech, SpeechSettings settings, SpeechPrefsStore prefs, SpeechUsageStore usage,
        AppDbContext db, TimeProvider clock, CancellationToken ct)
    {
        await settings.EnsureLoadedAsync(ct);
        var uid = user.FindFirstValue(ClaimTypes.NameIdentifier)!;
        var status = speech.Status;
        var mine = prefs.Read(uid);
        object? used = null;
        if (settings.Cap is { } cap)
        {
            var id = int.Parse(uid);
            var zone = await db.Users.Where(u => u.Id == id).Select(u => u.TimeZone).FirstOrDefaultAsync(ct);
            var month = SpeechUsageStore.Month(clock.GetUtcNow(), zone);
            used = new { usedMinutes = (int)Math.Ceiling(usage.Used(uid, month) / 60), capMinutes = cap };
        }
        return Results.Ok(new
        {
            engine = settings.Engine,
            host = settings.Engine == SpeechEngines.External ? settings.External?.Host : null,
            status.State, status.Model, status.Active, status.Done, status.Total, status.Error, status.ManagedByConfig,
            canManage = user.IsInRole("Admin") && !IsApiKey(user),
            models = speech.Models.Select(m => new { m.Id, m.Bytes }),
            mine = new
            {
                writeOut = settings.Engine == SpeechEngines.External
                    ? mine.AgreedHost is not null && mine.AgreedHost == settings.External?.Host
                    : mine.WriteOut,
                mine.AddAutomatically,
            },
            usage = used,
        });
    }

    private static async Task<IResult> Dictate(
        HttpRequest request, ClaimsPrincipal user, SpeechSettings settings, AudioTranscriptionService transcription,
        CancellationToken ct)
    {
        if (IsApiKey(user)) return Results.Json(new { error = "Use the app, not an API key." }, statusCode: StatusCodes.Status403Forbidden);
        await settings.EnsureLoadedAsync(ct);
        if (!transcription.Dictates)
            return Results.Conflict(new { code = "unavailable", error = "Voice to text isn't set up on this server." });

        using var audio = new MemoryStream();
        var chunk = new byte[64 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, ct)) > 0)
        {
            if (audio.Length + read > MaxDictationBytes)
                return Results.Json(new { error = "That recording is too long." }, statusCode: StatusCodes.Status413PayloadTooLarge);
            audio.Write(chunk, 0, read);
        }
        if (!AudioTranscriptionService.IsWav(audio)) return Results.BadRequest(new { error = "Send a WAV recording." });

        audio.Position = 0;
        return Results.Ok(new { text = await transcription.DictateAsync(audio, ct) });
    }

    private static async Task<IResult> PutMine(
        SpeechMineWrite body, ClaimsPrincipal user, SpeechSettings settings, SpeechPrefsStore prefs, TimeProvider clock,
        CancellationToken ct)
    {
        if (IsApiKey(user)) return Results.Json(new { error = "Use the app, not an API key." }, statusCode: StatusCodes.Status403Forbidden);
        await settings.EnsureLoadedAsync(ct);
        var uid = user.FindFirstValue(ClaimTypes.NameIdentifier)!;
        var external = settings.Engine == SpeechEngines.External ? settings.External : null;
        if (external is not null && body.WriteOut == true && body.Host != external.Host)
            return Results.Json(new { code = "host_changed", error = "The transcription service changed. Check where recordings go, then agree again." },
                statusCode: StatusCodes.Status409Conflict);

        prefs.Update(uid, p =>
        {
            if (body.AddAutomatically is { } add) p = p with { AddAutomatically = add };
            if (body.WriteOut is not { } write) return p;
            if (external is null) return p with { WriteOut = write };
            return write
                ? p with { AgreedHost = external.Host, AgreedAt = clock.GetUtcNow().UtcDateTime }
                : p with { AgreedHost = null, AgreedAt = null };
        });
        return Results.NoContent();
    }

    private static async Task<IResult> AdminGet(SpeechSettings settings, InstanceConfigStore config, CancellationToken ct)
    {
        await config.EnsureLoadedAsync(ct);
        return Results.Ok(new
        {
            engine = settings.Engine,
            url = config.GetOrEmpty(SpeechKeys.Url),
            hasKey = config.Has(SpeechKeys.Key),
            externalAvailable = settings.ExternalAvailable,
            model = config.GetOrEmpty(SpeechKeys.Model),
            metered = settings.Metered,
            capMinutes = settings.CapMinutes,
        });
    }

    private static async Task<IResult?> CheckAddressAsync(
        string url, bool allowHost, InstanceConfigStore config, OutboundPolicy outbound, CancellationToken ct)
    {
        var previous = config.Get(OutboundPolicy.AllowedHostsKey);
        if (allowHost && Uri.TryCreate(url, UriKind.Absolute, out var parsed) && OutboundPolicy.Normalize(parsed.Host) is { } host)
        {
            var hosts = OutboundPolicy.ParseList(previous);
            if (!hosts.Contains(host) && hosts.Count < OutboundPolicy.MaxAllowedHosts)
                await config.SetAsync(new Dictionary<string, string?> { [OutboundPolicy.AllowedHostsKey] = string.Join('\n', [.. hosts, host]) }, ct);
        }
        if (await outbound.CheckUrlAsync(url, ct) is not { } problem) return null;
        await config.SetAsync(new Dictionary<string, string?> { [OutboundPolicy.AllowedHostsKey] = previous }, ct);
        Uri.TryCreate(url, UriKind.Absolute, out var shown);
        return Results.BadRequest(new
        {
            code = problem,
            host = shown?.Host,
            error = problem switch
            {
                OutboundPolicy.Problems.NotAUrl => "Enter the service's full address, for example https://api.openai.com/v1.",
                OutboundPolicy.Problems.NeedsHttps => "Use an https address. A plain http address works only for a host on your allowed list.",
                OutboundPolicy.Problems.HostNotAllowed => "That service is on your own network. Allow it first so Papyra may connect to it.",
                OutboundPolicy.Problems.Unresolvable => "That address could not be found.",
                _ => "Papyra can't connect to that address.",
            },
        });
    }

    private static async Task<IResult> AdminPut(
        SpeechAdminWrite body, SpeechSettings settings, InstanceConfigStore config, OutboundPolicy outbound, CancellationToken ct)
    {
        await config.EnsureLoadedAsync(ct);
        if (!settings.ExternalAvailable && (body.Engine == SpeechEngines.External || body.Url is not null || body.Key is not null))
            return Results.BadRequest(new { error = "External transcription services are switched off on this server." });
        var values = new Dictionary<string, string?>();
        if (body.Engine is not null)
        {
            if (SpeechEngines.Parse(body.Engine) is not { } engine) return Results.BadRequest(new { error = "Choose off, this server or an external service." });
            values[SpeechKeys.Engine] = engine;
        }
        if (body.Url is not null)
        {
            var url = body.Url.Trim().TrimEnd('/');
            if (url.Length > 0 && await CheckAddressAsync(url, body.AllowHost == true, config, outbound, ct) is { } refusal) return refusal;
            values[SpeechKeys.Url] = url;
        }
        if (body.Key is not null) values[SpeechKeys.Key] = body.Key.Trim();
        if (body.Model is not null) values[SpeechKeys.Model] = body.Model.Trim();
        if (body.Metered is { } metered) values[SpeechKeys.Metered] = metered ? "true" : "false";
        if (body.CapMinutes is { } cap)
        {
            if (cap is < 0 or > 1_000_000) return Results.BadRequest(new { error = "Enter a number of minutes, or leave it empty." });
            values[SpeechKeys.CapMinutes] = cap == 0 ? string.Empty : cap.ToString();
        }

        string After(string key) => values.TryGetValue(key, out var v) ? v ?? string.Empty : config.GetOrEmpty(key);
        if (After(SpeechKeys.Engine) == SpeechEngines.External && (After(SpeechKeys.Url).Length == 0 || After(SpeechKeys.Model).Length == 0))
            return Results.BadRequest(new { error = "An external service needs its address and a model name." });

        if (values.Count > 0) await config.SetAsync(values, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> AdminTest(
        SpeechAdminWrite body, SpeechSettings settings, InstanceConfigStore config, OutboundPolicy outbound,
        ExternalTranscriber transcriber, CancellationToken ct)
    {
        if (!settings.ExternalAvailable) return Results.NotFound();
        await config.EnsureLoadedAsync(ct);
        var url = (body.Url ?? config.GetOrEmpty(SpeechKeys.Url)).Trim().TrimEnd('/');
        var model = (body.Model ?? config.GetOrEmpty(SpeechKeys.Model)).Trim();
        var key = body.Key?.Trim() ?? config.Get(SpeechKeys.Key);
        if (url.Length == 0 || model.Length == 0) return Results.BadRequest(new { error = "Enter the address and the model name first." });
        if (await CheckAddressAsync(url, body.AllowHost == true, config, outbound, ct) is { } refusal) return refusal;
        if (body.Key is null && url != config.GetOrEmpty(SpeechKeys.Url)) key = null;

        using var clip = SpeechProbe.Silence(seconds: 2);
        try
        {
            await transcriber.SendAsync(new ExternalEndpoint(url, string.IsNullOrEmpty(key) ? null : key, model), clip, "test.wav", ct);
            return Results.Ok(new { ok = true });
        }
        catch (MediaJobRefused ex)
        {
            return Results.Ok(new { ok = false, code = ex.Code });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return Results.Ok(new { ok = false, code = "unreachable" });
        }
    }

    private static IResult Managed() => Results.Conflict(
        new { code = "managed", error = "The speech model is set by your server's configuration." });

    private static bool IsApiKey(ClaimsPrincipal user) => user.Identity?.AuthenticationType == "ApiKey";
}
