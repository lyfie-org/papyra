using System.Security.Claims;
using Papyra.Api.Storage;
using Papyra.Api.Storage.Capture;
using Papyra.Api.Storage.Channels;

namespace Papyra.Api.Features;

public sealed record CaptureChannelWrite(bool? Accept, string? Target, string? TodoNoteId);

public static class CaptureEndpoints
{
    public static void MapCapture(this WebApplication app)
    {
        var group = app.MapGroup("/api/capture").RequireAuthorization().WithTags("Capture");
        group.AddEndpointFilter(async (context, next) =>
            context.HttpContext.User.Identity?.AuthenticationType == "ApiKey"
                ? Results.Json(new { error = "Use the app, not an API key." }, statusCode: StatusCodes.Status403Forbidden)
                : await next(context));
        group.MapGet("/", Get).WithSummary("What my chats may put into Papyra, and what they added lately");
        group.MapPut("/{channel}", Put).WithSummary("Turn capture on or off for a chat service, and choose where it goes");
        group.MapPost("/{id}/undo", Undo).WithSummary("Take back something a chat added, within ten minutes");
    }

    private static int Me(ClaimsPrincipal user) => int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);

    private static async Task<IResult> Get(
        ClaimsPrincipal user, CaptureLinks links, CaptureSettingsStore settings, CaptureHistory history,
        InstanceConfigStore config, NtfyCapture ntfy, DiscordCapture discord, TimeProvider clock, CancellationToken ct)
    {
        var me = Me(user);
        var uid = me.ToString();
        var saved = settings.Read(uid);
        var now = clock.GetUtcNow().UtcDateTime;
        var channels = new List<object>();
        foreach (var channel in CaptureLinks.Receiving)
        {
            var serverOn = await links.IsOnForServerAsync(channel, ct);
            var destination = await links.DestinationAsync(me, channel, ct);
            var choice = saved.For(channel);
            string? sendTo = null, problem = null;
            var linked = destination is not null;
            if (channel == NotificationCatalog.Discord)
            {
                if (destination is not null && destination.Kind != DiscordChannel.DirectKind)
                {
                    linked = false;
                    problem = "needs_direct";
                }
                else if (linked)
                {
                    sendTo = config.GetOrEmpty(ChannelKeys.DiscordBotUsername);
                    if (choice.Accept) problem = discord.Problem;
                }
            }
            if (channel == NotificationCatalog.Ntfy && destination is not null && links.NtfyTopic(destination) is { } topic)
            {
                if (!NtfyInbox.TopicFits(topic)) problem = "topic_unsuitable";
                else
                {
                    sendTo = $"{NtfyChannel.ServerUrl(config)}/{topic}{NtfyInbox.Suffix}";
                    if (choice.Accept) problem = ntfy.Problem(me);
                }
            }
            channels.Add(new
            {
                channel, serverOn, linked, accept = choice.Accept, target = choice.Target,
                todoNoteId = choice.TodoNoteId, sendTo, problem,
                recent = history.Recent(uid, channel).Select(e => new
                {
                    e.Id, e.At, e.Where, e.NoteId, e.Day, e.Undone,
                    canUndo = !e.Undone && now - e.At <= CaptureRouter.UndoWindow,
                }),
            });
        }
        return Results.Ok(new { channels });
    }

    private static async Task<IResult> Put(
        string channel, CaptureChannelWrite body, ClaimsPrincipal user, CaptureLinks links, CaptureSettingsStore settings,
        VaultState state, NtfyCapture ntfy, DiscordCapture discord, CancellationToken ct)
    {
        if (!CaptureLinks.Receiving.Contains(channel)) return Results.NotFound();
        var me = Me(user);
        var uid = me.ToString();
        var next = settings.Read(uid).For(channel);

        if (body.Target is not null)
        {
            if (CaptureTargets.Normalize(body.Target) != body.Target)
                return Results.BadRequest(new { error = "Choose the inbox, the journal or a to-do list." });
            next = next with { Target = body.Target };
        }
        if (body.TodoNoteId is { Length: 0 }) next = next with { TodoNoteId = null };
        else if (body.TodoNoteId is { } listId)
        {
            if (state.PathFor(uid, listId) is not { } path || !state.TryGet(uid, path, out var note)
                || note.Kind != "todo" || note.Trashed)
                return Results.BadRequest(new { error = "That to-do list doesn't exist." });
            next = next with { TodoNoteId = listId };
        }
        if (body.Accept is { } accept)
        {
            if (accept && await Refusal(me, channel, links, ct) is { } refusal) return refusal;
            next = next with { Accept = accept };
        }

        settings.SetChannel(uid, channel, next);
        if (channel == NotificationCatalog.Ntfy) ntfy.Nudge();
        if (channel == NotificationCatalog.Discord) discord.Nudge();
        return Results.NoContent();
    }

    private static async Task<IResult?> Refusal(int userId, string channel, CaptureLinks links, CancellationToken ct)
    {
        static IResult Conflict(string code, string error) =>
            Results.Json(new { code, error }, statusCode: StatusCodes.Status409Conflict);

        if (!await links.IsOnForServerAsync(channel, ct))
            return Conflict("off", "An administrator hasn't turned this notification service on.");
        if (await links.DestinationAsync(userId, channel, ct) is not { } destination)
            return Conflict("not_linked", "Connect this notification service first.");
        if (channel == NotificationCatalog.Discord && destination.Kind != DiscordChannel.DirectKind)
            return Conflict("needs_direct", "A channel webhook can only send. Connect Discord direct messages to capture from it.");
        if (channel == NotificationCatalog.Ntfy && (links.NtfyTopic(destination) is not { } topic || !NtfyInbox.TopicFits(topic)))
            return Conflict("topic_unsuitable",
                $"Anyone who knows the topic could add to your notes, so it needs {NtfyEndpoints.StrongTopicLength} to {NtfyInbox.MaxTopicLength} characters. Set ntfy up again with a new topic.");
        return null;
    }

    private static async Task<IResult> Undo(
        string id, ClaimsPrincipal user, CaptureRouter router, CaptureHistory history, CancellationToken ct)
    {
        var me = Me(user);
        if (history.Find(me.ToString(), id) is not { } entry) return Results.NotFound();
        var reply = await router.UndoAsync(me, entry.Channel, id, ct);
        return reply is null ? Results.NotFound() : Results.Ok(new { ok = reply.Text == CaptureCopy.Undone, message = reply.Text });
    }
}
