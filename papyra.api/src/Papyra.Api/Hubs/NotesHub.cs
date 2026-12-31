using Microsoft.AspNetCore.SignalR;
using Papyra.Api.Models;

namespace Papyra.Api.Hubs;

// Real-time bridge to clients. The observer broadcasts metadata-only events here
// after the debouncer confirms an external change; clients invalidate their grid
// and fetch the body only for the open note. No methods — push-only hub.
public sealed class NotesHub : Hub
{
    public override async Task OnConnectedAsync()
    {
        if (Context.UserIdentifier is { Length: > 0 } uid)
            await Groups.AddToGroupAsync(Context.ConnectionId, OtherDevices.GroupOf(uid));
        await base.OnConnectedAsync();
    }
}

public static class OtherDevices
{
    public const string ConnectionHeader = "X-Papyra-Connection";

    public static string GroupOf(string uid) => $"user:{uid}";

    public static void TellOthers(this IHubContext<NotesHub> hub, HttpContext http, string uid, string what, object about)
    {
        var sender = http.Request.Headers[ConnectionHeader].ToString();
        var others = sender.Length is > 0 and <= 128
            ? hub.Clients.GroupExcept(GroupOf(uid), [sender])
            : hub.Clients.User(uid);
        var logger = http.RequestServices.GetRequiredService<ILogger<NotesHub>>();
        _ = SendAsync();

        async Task SendAsync()
        {
            try
            {
                await others.SendAsync(what, about, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not tell the person's other devices about a change");
            }
        }
    }
}

// WebSocket payload discipline: broadcast YAML/metadata only, never the body.
public sealed record NoteMetadata(
    string Id,
    string Title,
    IReadOnlyList<string> Tags,
    string? Color,
    bool Pinned)
{
    public static NoteMetadata From(Note note) =>
        new(note.Id, note.Title, note.Tags, note.Color, note.Pinned);
}
