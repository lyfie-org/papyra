using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Papyra.Api.Storage.Channels;

namespace Papyra.Api.Storage.Capture;

public sealed class DiscordCapture(
    CaptureRouter router, CaptureLinks links, DiscordBot bot, DiscordGateway gateway, OutboundPolicy outbound,
    ILogger<DiscordCapture> logger) : BackgroundService
{
    public const string UndoPrefix = "u:";
    private const int VoiceMessageFlag = 1 << 13;
    private const int MaxLongTextBytes = 4 * CaptureRouter.MaxTextLength;

    private static readonly TimeSpan SyncEvery = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SettledAfter = TimeSpan.FromMinutes(1);

    private readonly SemaphoreSlim _nudge = new(0, 1);
    private readonly Channel<(string Token, JsonElement Message)> _inbox =
        Channel.CreateBounded<(string, JsonElement)>(new BoundedChannelOptions(200) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly Queue<string> _handled = new();

    private volatile string? _problem;

    public string? Problem => _problem;

    public void Nudge()
    {
        try { _nudge.Release(); }
        catch (SemaphoreFullException) { }
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        var reading = Task.Run(() => HandleQueueAsync(stop), CancellationToken.None);
        (string Token, CancellationTokenSource Stop, Task Running)? current = null;
        try
        {
            await _nudge.WaitAsync(TimeSpan.FromSeconds(15), stop);
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    var token = await links.DiscordTokenToListenWithAsync(stop);
                    if (current is { } running && running.Token != token)
                    {
                        await running.Stop.CancelAsync();
                        await running.Running;
                        running.Stop.Dispose();
                        current = null;
                        _problem = null;
                    }
                    if (current is null && token is not null)
                    {
                        var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop);
                        current = (token, cancel, Task.Run(() => ConnectAsync(token, cancel.Token), CancellationToken.None));
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning("Looking for Discord listeners failed ({Type})", ex.GetType().Name);
                }
                await _nudge.WaitAsync(SyncEvery, stop);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (current is { } running)
            {
                await running.Stop.CancelAsync();
                await running.Running;
                running.Stop.Dispose();
            }
            _inbox.Writer.TryComplete();
            await reading;
        }
    }

    private async Task ConnectAsync(string token, CancellationToken stop)
    {
        var session = new DiscordGatewaySession();
        string? url = null;
        var failures = 0;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    if (url is null)
                    {
                        var (found, refused) = await bot.GatewayUrlAsync(token, stop);
                        if (refused)
                        {
                            await GiveUpAsync(stop);
                            return;
                        }
                        url = found;
                    }

                    if (url is null) _problem = "unreachable";
                    else
                    {
                        var started = Stopwatch.GetTimestamp();
                        var end = await gateway.RunAsync(url, token, session,
                            () => _problem = null, (name, data) => Receive(token, name, data), stop);
                        if (Stopwatch.GetElapsedTime(started) > SettledAfter) failures = 0;
                        if (end == DiscordGatewayEnd.Refused)
                        {
                            await GiveUpAsync(stop);
                            return;
                        }
                        if (session.ResumeUrl is { } resume && !bot.IsGatewayAddress(resume)) session.Clear();
                        if (failures > 2) _problem = "unreachable";
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning("The Discord connection failed ({Type})", ex.GetType().Name);
                    _problem = "unreachable";
                }

                failures++;
                await Task.Delay(Backoff(failures), stop);
            }
        }
        catch (OperationCanceledException) { }
    }

    internal static TimeSpan Backoff(int failures) =>
        TimeSpan.FromSeconds(Math.Min(120, Math.Pow(2, Math.Min(failures - 1, 7))));

    private async Task GiveUpAsync(CancellationToken stop)
    {
        _problem = "refused";
        logger.LogWarning("Discord refused the bot's token, so nothing is being received");
        await Task.Delay(Timeout.InfiniteTimeSpan, stop);
    }

    private void Receive(string token, string name, JsonElement data)
    {
        if (name == "MESSAGE_CREATE") _inbox.Writer.TryWrite((token, data));
        else if (name == "INTERACTION_CREATE") _ = Task.Run(() => SafelyAsync(() => UndoAsync(data)));
    }

    private async Task HandleQueueAsync(CancellationToken stop)
    {
        try
        {
            await foreach (var (token, message) in _inbox.Reader.ReadAllAsync(stop))
                await SafelyAsync(() => HandleAsync(token, message));
        }
        catch (OperationCanceledException) { }
    }

    private async Task SafelyAsync(Func<Task> work)
    {
        try { await work(); }
        catch (Exception ex)
        {
            logger.LogWarning("A Discord message could not be handled ({Type})", ex.GetType().Name);
        }
    }

    private async Task HandleAsync(string token, JsonElement message)
    {
        var ct = CancellationToken.None;
        if (message.TryGetProperty("guild_id", out _) || Text(message, "channel_id") is not { } channelId) return;
        if (!message.TryGetProperty("author", out var author) || Text(author, "id") is not { } authorId) return;
        if (author.TryGetProperty("bot", out var isBot) && isBot.ValueKind == JsonValueKind.True) return;
        var type = Number(message, "type");
        if (type is not (0 or 19)) return;

        if (Text(message, "id") is { } messageId)
        {
            if (_handled.Contains(messageId)) return;
            _handled.Enqueue(messageId);
            if (_handled.Count > 100) _handled.Dequeue();
        }
        if (!await links.IsOnForServerAsync(NotificationCatalog.Discord, ct)) return;
        if (await links.DiscordUserAsync(authorId, ct) is not { } userId) return;

        foreach (var capture in await MessagesAsync(userId, message, ct))
        {
            if (await router.HandleAsync(capture, ct) is not { } reply) continue;
            if (!await bot.PostAsync(token, channelId, ReplyBody(reply.Text, reply.UndoId), ct))
                logger.LogInformation("A Discord reply was not delivered");
        }
    }

    private static object ReplyBody(string text, string? undoId)
    {
        var body = new Dictionary<string, object> { ["content"] = text, ["allowed_mentions"] = new { parse = Array.Empty<string>() } };
        if (undoId is not null)
            body["components"] = new[]
            {
                new { type = 1, components = new[] { new { type = 2, style = 2, label = "Undo", custom_id = UndoPrefix + undoId } } },
            };
        return body;
    }

    private sealed record Attachment(string Name, string Url, string? Type);

    private async Task<List<CaptureMessage>> MessagesAsync(int userId, JsonElement message, CancellationToken ct)
    {
        const string channel = NotificationCatalog.Discord;
        var text = Text(message, "content");
        if (string.IsNullOrWhiteSpace(text)) text = null;
        var unsupported = new CaptureMessage(userId, channel, null, Unsupported: true);
        var files = new List<Attachment>();
        if (message.TryGetProperty("attachments", out var attachments) && attachments.ValueKind == JsonValueKind.Array)
            foreach (var a in attachments.EnumerateArray())
                if (Text(a, "url") is { } url)
                    files.Add(new Attachment(Text(a, "filename") ?? "file", url, Text(a, "content_type")));

        if ((Number(message, "flags") & VoiceMessageFlag) != 0)
        {
            var spoken = files.FirstOrDefault(f => bot.IsFileAddress(f.Url));
            return spoken is null
                ? [unsupported]
                : [new CaptureMessage(userId, channel, null,
                    Voice: cancel => CappedDownload.GetAsync(outbound.Client, spoken.Url, CaptureSink.MaxAudioBytes, null, cancel))];
        }

        var captures = new List<CaptureMessage>();
        var others = false;
        foreach (var file in files)
        {
            var ours = bot.IsFileAddress(file.Url);
            if (ours && file.Type?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true)
            {
                captures.Add(new CaptureMessage(userId, channel, text,
                    cancel => CappedDownload.GetAsync(outbound.Client, file.Url, CaptureSink.MaxImageBytes, null, cancel), file.Name));
                text = null;
            }
            else if (ours && file.Name == "message.txt"
                && await CappedDownload.GetAsync(outbound.Client, file.Url, MaxLongTextBytes, null, ct) is { } bytes)
                text = text is null ? Encoding.UTF8.GetString(bytes) : $"{text}\n\n{Encoding.UTF8.GetString(bytes)}";
            else others = true;
        }
        if (text is not null) captures.Insert(0, new CaptureMessage(userId, channel, text));
        if (others || captures.Count == 0) captures.Add(unsupported);
        return captures;
    }

    private async Task UndoAsync(JsonElement interaction)
    {
        var ct = CancellationToken.None;
        if (Number(interaction, "type") != 3 || interaction.TryGetProperty("guild_id", out _)) return;
        if (Text(interaction, "id") is not { } id || Text(interaction, "token") is not { } token) return;
        if (!interaction.TryGetProperty("user", out var user) || Text(user, "id") is not { } discordUser) return;
        var data = interaction.TryGetProperty("data", out var d) ? Text(d, "custom_id") : null;

        CaptureReply? reply = null;
        if (data?.StartsWith(UndoPrefix, StringComparison.Ordinal) == true
            && await links.IsOnForServerAsync(NotificationCatalog.Discord, ct)
            && await links.DiscordUserAsync(discordUser, ct) is { } userId)
            reply = await router.UndoAsync(userId, NotificationCatalog.Discord, data[UndoPrefix.Length..], ct);

        await bot.AnswerInteractionAsync(id, token, reply?.Text, ct);
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetInt32(out var number) ? number : 0;
}
