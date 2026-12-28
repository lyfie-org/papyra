using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Papyra.Api.Collab;
using Papyra.Api.Storage;

namespace Papyra.Api.Features;

public sealed record ClipWrite(
    string? Url, string? Title, string? Markdown, string? Selection, List<string>? Tags,
    string? Collection, string? Note, bool? SaveImages, bool? Fetch, bool? Again);

public static class ClipEndpoints
{
    public const string RateLimit = "clip";
    public const int MaxRequestBytes = 8 * 1024 * 1024;

    public static void MapClip(this WebApplication app)
    {
        var g = app.MapGroup("/api/clip").RequireAuthorization().WithTags("Clip");
        g.MapGet("/", () => Results.Ok(new { ok = true, defaultCollection = CaptureSink.DefaultCollection }))
            .WithSummary("Check a clipper connection")
            .WithDescription("Answers when the key (or session) may save clips. It reads nothing of yours.");
        g.MapPost("/", SaveAsync).RequireRateLimiting(RateLimit)
            .WithMetadata(new RequestSizeLimitAttribute(MaxRequestBytes))
            .WithSummary("Save a page, a selection or a bookmark")
            .WithDescription("{ url, title?, markdown?, selection?, note?, tags?, collection?, saveImages?, fetch?, again? }. Makes a new note in the collection (Inbox when none is given) with source: and clipped: in its front matter. selection saves a quote; markdown saves the article the caller extracted; fetch asks this server to read the page itself; none of them saves a bookmark. The same page saved the same way again returns the first note with created: false, unless again is true, which makes a new note.");
    }

    private static async Task<IResult> SaveAsync(ClipWrite body, ClaimsPrincipal user, CaptureSink sink, CancellationToken ct)
    {
        var uid = user.FindFirstValue(ClaimTypes.NameIdentifier)!;
        var actor = user.Identity?.AuthenticationType == "ApiKey"
            && int.TryParse(user.FindFirstValue(LiveAgentEdits.KeyIdClaim), out var keyId)
                ? new CaptureActor(-keyId, user.FindFirstValue(LiveAgentEdits.KeyNameClaim) ?? "Clipper")
                : CaptureActor.Owner;

        var result = await sink.ClipAsync(uid, new ClipRequest(
            body.Url, body.Title, body.Markdown, body.Selection, body.Tags, body.Collection, body.Note,
            body.SaveImages ?? false, body.Fetch ?? false, body.Again ?? false), actor, ct);

        return result.Status switch
        {
            ClipStatus.Invalid => Results.UnprocessableEntity(new { error = result.Error, code = "invalid" }),
            ClipStatus.TooLarge => Results.Json(new { error = result.Error, code = "too_large" }, statusCode: StatusCodes.Status413PayloadTooLarge),
            _ => Results.Ok(new { id = result.Id, created = result.Status == ClipStatus.Saved, images = result.Images }),
        };
    }
}
