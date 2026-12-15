using System.Security.Claims;
using Papyra.Api.Storage.Speech;

namespace Papyra.Api.Features;

public sealed record SpeechDownloadWrite(string? Model);

public static class TranscriptionEndpoints
{
    public static void MapTranscription(this WebApplication app)
    {
        var group = app.MapGroup("/api/transcription").RequireAuthorization().WithTags("Transcription");
        group.MapGet("/", (ClaimsPrincipal user, SpeechModelService speech) =>
        {
            var status = speech.Status;
            return Results.Ok(new
            {
                status.State, status.Model, status.Active, status.Done, status.Total, status.Error, status.ManagedByConfig,
                canManage = user.IsInRole("Admin") && !IsApiKey(user),
                models = speech.Models.Select(m => new { m.Id, m.Bytes }),
            });
        }).WithSummary("Whether voice notes can be written out, and the speech model behind it");

        var manage = group.MapGroup(string.Empty).RequireAuthorization(p => p.RequireRole("Admin"));
        manage.AddEndpointFilter(async (context, next) =>
            IsApiKey(context.HttpContext.User)
                ? Results.Json(new { error = "Use the app, not an API key." }, statusCode: StatusCodes.Status403Forbidden)
                : await next(context));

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

    private static IResult Managed() => Results.Conflict(
        new { code = "managed", error = "The speech model is set by your server's configuration." });

    private static bool IsApiKey(ClaimsPrincipal user) => user.Identity?.AuthenticationType == "ApiKey";
}
