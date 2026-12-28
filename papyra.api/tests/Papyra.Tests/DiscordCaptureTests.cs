using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Papyra.Api.Data;
using Papyra.Api.Models;
using Papyra.Api.Storage;
using Papyra.Api.Storage.Capture;
using Papyra.Api.Storage.Channels;
using static Papyra.Tests.JournalEndpointsTests;

namespace Papyra.Tests;

public sealed class DiscordCaptureTests : IAsyncLifetime
{
    private const string BotToken = "MTAx.fake.SECRET-discord-token";
    private const string Me = "111111111111111111";

    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private sealed record Rest(string Path, string? Auth, JsonElement Body);

    private sealed record Sent(int Connection, int Op, JsonElement Data);

    private WebApplication _server = null!;
    private string _url = string.Empty;
    private readonly ConcurrentQueue<Rest> _rest = new();
    private readonly ConcurrentQueue<Sent> _gateway = new();
    private readonly ConcurrentQueue<string> _downloads = new();
    private readonly ConcurrentQueue<string> _logged = new();
    private Channel<(string? Frame, int Close)> _push = Channel.CreateUnbounded<(string?, int)>();
    private volatile bool _acknowledge = true;
    private volatile int _heartbeatMs = 45_000;
    private int _connections, _closedByClient, _sequence, _nextId = 1000;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.WebHost.UseShutdownTimeout(TimeSpan.FromSeconds(1));
        _server = builder.Build();
        _server.UseWebSockets();
        _server.Run(Serve);
        await _server.StartAsync();
        _url = _server.Urls.First();
    }

    public async Task DisposeAsync()
    {
        _push.Writer.TryComplete();
        await _server.DisposeAsync();
    }

    private async Task Serve(HttpContext ctx)
    {
        var path = ctx.Request.Path.Value!;
        if (ctx.WebSockets.IsWebSocketRequest)
        {
            await Gateway(await ctx.WebSockets.AcceptWebSocketAsync(), ctx.RequestAborted);
            return;
        }
        if (path.StartsWith("/files/", StringComparison.Ordinal))
        {
            _downloads.Enqueue(path);
            await ctx.Response.Body.WriteAsync(path.EndsWith(".txt", StringComparison.Ordinal)
                ? Encoding.UTF8.GetBytes("a very long message")
                : path.EndsWith(".ogg", StringComparison.Ordinal) ? AudioSamples.Tone : Png);
            return;
        }
        if (path == "/api/gateway/bot")
        {
            await ctx.Response.WriteAsJsonAsync(new { url = _url.Replace("http:", "ws:") + "/gateway" });
            return;
        }
        using var body = await JsonDocument.ParseAsync(ctx.Request.Body);
        _rest.Enqueue(new Rest(path, ctx.Request.Headers.Authorization.FirstOrDefault(), body.RootElement.Clone()));
        await ctx.Response.WriteAsync("{}");
    }

    private async Task Gateway(WebSocket socket, CancellationToken ct)
    {
        var number = Interlocked.Increment(ref _connections);
        var outgoing = _push = Channel.CreateUnbounded<(string? Frame, int Close)>();
        void Frame(object value) => outgoing.Writer.TryWrite((JsonSerializer.Serialize(value), 0));

        var writing = Task.Run(async () =>
        {
            await foreach (var (frame, close) in outgoing.Reader.ReadAllAsync(ct))
            {
                if (frame is null)
                {
                    await socket.CloseOutputAsync((WebSocketCloseStatus)close, "bye", ct);
                    return;
                }
                await socket.SendAsync(Encoding.UTF8.GetBytes(frame), WebSocketMessageType.Text, true, ct);
            }
        }, ct);

        Frame(new { op = 10, d = new { heartbeat_interval = _heartbeatMs } });
        var buffer = new byte[16 * 1024];
        try
        {
            while (true)
            {
                var result = await socket.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close) break;
                using var doc = JsonDocument.Parse(buffer.AsMemory(0, result.Count));
                var op = doc.RootElement.GetProperty("op").GetInt32();
                _gateway.Enqueue(new Sent(number, op, doc.RootElement.GetProperty("d").Clone()));
                if (op == 1 && _acknowledge) Frame(new { op = 11 });
                if (op == 2)
                    Frame(new
                    {
                        op = 0, s = Interlocked.Increment(ref _sequence), t = "READY",
                        d = new { session_id = "session-1", resume_gateway_url = _url.Replace("http:", "ws:") + "/resume" },
                    });
                if (op == 6) Frame(new { op = 0, s = Interlocked.Increment(ref _sequence), t = "RESUMED", d = new { } });
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { }
        Interlocked.Increment(ref _closedByClient);
        outgoing.Writer.TryComplete();
        try { await writing; }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { }
    }

    private Task With(Func<App, Task> test) => WithAppAsync(test, services: s =>
    {
        s.AddSingleton<ILoggerProvider>(new CaptureTransportTests.Warnings(_logged));
        s.RemoveAll<OutboundPolicy>();
        s.AddSingleton(sp => new OutboundPolicy(sp.GetRequiredService<InstanceConfigStore>(), allowLoopback: true));
        CaptureTransportTests.WithoutNotificationDelivery(s);
        s.RemoveAll<DiscordBot>();
        s.AddSingleton(sp => new DiscordBot(sp.GetRequiredService<OutboundPolicy>()) { ApiBase = _url + "/api" });
    });

    private static Task Configure(App app, bool bot = true) =>
        app.Factory.Services.GetRequiredService<InstanceConfigStore>().SetAsync(new Dictionary<string, string?>
        {
            [ChannelKeys.Enabled(NotificationCatalog.Discord)] = "true",
            [ChannelKeys.DiscordBotToken] = bot ? BotToken : string.Empty,
            [ChannelKeys.DiscordBotUsername] = bot ? "PapyraBot" : string.Empty,
        });

    private static async Task Link(App app, string kind = DiscordChannel.DirectKind)
    {
        using var scope = app.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.ChannelDestinations.Add(new ChannelDestination
        {
            UserId = int.Parse(app.Uid), Channel = NotificationCatalog.Discord, Kind = kind, Handle = Me,
            Label = "Discord", Verified = true, Enabled = true, CreatedUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private static Task<HttpResponseMessage> Switch(App app, bool accept) =>
        app.Client.PutAsJsonAsync("/api/capture/discord", new { accept });

    private async Task Until(Func<bool> done, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(40);
        while (!done() && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.True(done(), $"Timed out waiting for {what}. Connections: {_connections}, replies: {_rest.Count}. "
            + $"Warnings: {string.Join(" | ", _logged.TakeLast(8))}");
    }

    private async Task Listening(App app)
    {
        await Configure(app);
        await Link(app);
        Assert.Equal(HttpStatusCode.NoContent, (await Switch(app, true)).StatusCode);
        await Until(() => _gateway.Any(g => g.Op == 2), "an identify");
        await Task.Delay(100);
    }

    private void Dispatch(string name, object data) => _push.Writer.TryWrite((JsonSerializer.Serialize(new
    {
        op = 0, s = Interlocked.Increment(ref _sequence), t = name, d = data,
    }), 0));

    private void Dm(string content, object[]? attachments = null, string author = Me, bool bot = false, int flags = 0,
        string? guild = null, int type = 0, string? id = null)
    {
        var message = new Dictionary<string, object?>
        {
            ["id"] = id ?? (++_nextId).ToString(), ["channel_id"] = "555", ["content"] = content, ["type"] = type, ["flags"] = flags,
            ["author"] = new { id = author, bot }, ["attachments"] = attachments ?? [],
        };
        if (guild is not null) message["guild_id"] = guild;
        Dispatch("MESSAGE_CREATE", message);
    }

    private object File(string name, string type, string? url = null) =>
        new { filename = name, content_type = type, url = url ?? $"{_url}/files/{name}" };

    private async Task<Rest> Reply(int number)
    {
        await Until(() => _rest.Count >= number, $"reply {number}");
        return _rest.ElementAt(number - 1);
    }

    private static string Content(Rest reply) => reply.Body.GetProperty("content").GetString()!;

    private static async Task<string> Inbox(App app) =>
        (await app.Client.GetFromJsonAsync<List<Note>>("/api/notes"))!
            .Single(n => n.Title == CaptureRouter.InboxTitle).Body.Replace("\r\n", "\n");

    [Fact]
    public Task ConnectsOnlyOnceSwitchedOn_SavesADirectMessage_AndUndoesFromTheButton() => With(async app =>
    {
        await Configure(app);
        await Link(app);
        await Task.Delay(300);
        Assert.Equal(0, _connections);

        await Switch(app, true);
        await Until(() => _gateway.Any(g => g.Op == 2), "an identify");
        var identify = _gateway.Single(g => g.Op == 2).Data;
        Assert.Equal((BotToken, 4096), (identify.GetProperty("token").GetString(), identify.GetProperty("intents").GetInt32()));

        await Task.Delay(100);
        Dm("from the desktop", id: "42");
        var reply = await Reply(1);
        Assert.Equal(("/api/channels/555/messages", $"Bot {BotToken}", CaptureCopy.InboxAdded), (reply.Path, reply.Auth, Content(reply)));
        Assert.Equal("[]", reply.Body.GetProperty("allowed_mentions").GetProperty("parse").ToString());
        var button = reply.Body.GetProperty("components")[0].GetProperty("components")[0];
        var custom = button.GetProperty("custom_id").GetString()!;
        Assert.Equal(("Undo", 2), (button.GetProperty("label").GetString(), button.GetProperty("type").GetInt32()));
        Assert.Equal("from the desktop\n", await Inbox(app));

        Dm("from the desktop", id: "42");
        await Task.Delay(300);
        Assert.Single(_rest);

        Dispatch("INTERACTION_CREATE", new { id = "9", token = "itok", type = 3, user = new { id = "999999999999999999" }, data = new { custom_id = custom } });
        var stranger = await Reply(2);
        Assert.Equal(6, stranger.Body.GetProperty("type").GetInt32());
        Assert.Equal("from the desktop\n", await Inbox(app));

        Dispatch("INTERACTION_CREATE", new { id = "10", token = "itok2", type = 3, user = new { id = Me }, data = new { custom_id = custom } });
        var undone = await Reply(3);
        Assert.Equal("/api/interactions/10/itok2/callback", undone.Path);
        Assert.Null(undone.Auth);
        Assert.Equal(7, undone.Body.GetProperty("type").GetInt32());
        Assert.Equal(CaptureCopy.Undone, undone.Body.GetProperty("data").GetProperty("content").GetString());
        Assert.Equal("[]", undone.Body.GetProperty("data").GetProperty("components").ToString());
        Assert.Equal("", (await Inbox(app)).Trim());

        await Switch(app, false);
        await Until(() => _closedByClient >= 1, "the socket to close");
        await Task.Delay(1500);
        Assert.Equal(1, _connections);
    });

    [Fact]
    public Task IgnoresStrangersServersBotsAndSystemMessages() => With(async app =>
    {
        await Listening(app);
        Dm("let me in", author: "999999999999999999");
        Dm("in a server", guild: "1");
        Dm("another bot", bot: true);
        Dm("pinned a message", type: 6);
        Dm("mine");
        await Reply(1);
        await Task.Delay(200);
        Assert.Single(_rest);
        Assert.Equal("mine\n", await Inbox(app));
    });

    [Fact]
    public Task PicturesAndLongMessagesAreSaved_OtherFilesAreTurnedDown() => With(async app =>
    {
        await Listening(app);

        Dm("the gate", [File("gate.png", "image/png")]);
        Assert.Equal("Picture added to your Chat inbox.", Content(await Reply(1)));
        var body = await Inbox(app);
        Assert.Single(MediaRefParser.Extract(body));
        Assert.Contains("the gate", body);

        Dm("", [File("message.txt", "text/plain; charset=utf-8")]);
        Assert.Equal(CaptureCopy.InboxAdded, Content(await Reply(2)));
        Assert.Contains("a very long message", await Inbox(app));

        Dm("", [File("elsewhere.png", "image/png", "http://example.invalid/elsewhere.png")]);
        Assert.Equal(CaptureCopy.Unsupported, Content(await Reply(3)));

        Dm("", [File("voice-message.ogg", "audio/ogg")], flags: 8192);
        Assert.Equal(CaptureCopy.VoiceInbox, Content(await Reply(4)));
        Assert.Contains("![[chat-voice-", await Inbox(app));

        Dm("with a report", [File("report.pdf", "application/pdf")]);
        Assert.Equal(CaptureCopy.InboxAdded, Content(await Reply(5)));
        Assert.Equal(CaptureCopy.Unsupported, Content(await Reply(6)));
        Assert.Contains("with a report", await Inbox(app));

        Dm("");
        Assert.Equal(CaptureCopy.Unsupported, Content(await Reply(7)));
        Assert.Equal(["/files/gate.png", "/files/message.txt", "/files/voice-message.ogg"], _downloads);
    });

    [Fact]
    public Task ResumesAfterTheServerAsks_OrGoesQuiet_AndSignsInAgainWhenTheSessionIsGone() => With(async app =>
    {
        _heartbeatMs = 200;
        await Listening(app);
        await Until(() => _gateway.Count(g => g.Op == 1) >= 2, "heartbeats");

        Dm("before");
        await Reply(1);
        var seen = _sequence;
        _push.Writer.TryWrite(("""{"op":7,"d":null}""", 0));
        await Until(() => _gateway.Any(g => g.Op == 6), "a resume");
        var resume = _gateway.First(g => g.Op == 6).Data;
        Assert.Equal(("session-1", (long)seen), (resume.GetProperty("session_id").GetString(), resume.GetProperty("seq").GetInt64()));

        var resumes = _gateway.Count(g => g.Op == 6);
        _acknowledge = false;
        await Until(() => _gateway.Count(g => g.Op == 6) > resumes, "a resume after silence");
        _acknowledge = true;
        await Until(() => _gateway.Count(g => g.Connection == _connections && g.Op == 1) >= 3, "a steady connection");

        var identifies = _gateway.Count(g => g.Op == 2);
        _push.Writer.TryWrite(("""{"op":9,"d":false}""", 0));
        await Until(() => _gateway.Count(g => g.Op == 2) > identifies, "a fresh identify");

        await Task.Delay(300);
        Dm("after");
        await Reply(2);
        Assert.Equal("before\n\nafter\n", await Inbox(app));
    });

    [Fact]
    public Task StopsTrying_WhenDiscordRefusesTheToken_AndSaysSo() => With(async app =>
    {
        await Listening(app);
        _push.Writer.TryWrite((null, 4004));

        async Task<string?> Problem() => (await app.Client.GetFromJsonAsync<JsonElement>("/api/capture"))
            .GetProperty("channels").EnumerateArray().Single(c => c.GetProperty("channel").GetString() == "discord")
            .GetProperty("problem").GetString();

        for (var i = 0; i < 100 && await Problem() != "refused"; i++) await Task.Delay(100);
        Assert.Equal("refused", await Problem());
        await Task.Delay(2500);
        Assert.Equal(1, _connections);
    });

    [Fact]
    public Task NeedsTheBotAndADirectMessageLink() => With(async app =>
    {
        async Task<string?> Code()
        {
            var response = await Switch(app, true);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            return (await Json(response)).GetProperty("code").GetString();
        }

        await Configure(app, bot: false);
        Assert.Equal("off", await Code());
        await Configure(app);
        Assert.Equal("not_linked", await Code());
        await Link(app, DiscordChannel.WebhookKind);
        Assert.Equal("needs_direct", await Code());
        Assert.Equal(0, _connections);
    });

    [Fact]
    public void RepeatedFailures_StayWellUnderDiscordsDailySignInLimit()
    {
        Assert.Equal([1, 2, 4, 8, 16, 32, 64, 120, 120],
            Enumerable.Range(1, 9).Select(n => (int)DiscordCapture.Backoff(n).TotalSeconds));
        Assert.True(TimeSpan.FromDays(1) / DiscordCapture.Backoff(1000) < 1000);
    }

    [Fact]
    public void OnlyDiscordsOwnAddressesAreTrusted()
    {
        var bot = new DiscordBot(null!);
        Assert.True(bot.IsGatewayAddress("wss://gateway.discord.gg"));
        Assert.True(bot.IsGatewayAddress("wss://gateway-us-east1-b.discord.gg"));
        Assert.False(bot.IsGatewayAddress("ws://gateway.discord.gg"));
        Assert.False(bot.IsGatewayAddress("wss://discord.gg.example.com"));
        Assert.True(bot.IsFileAddress("https://cdn.discordapp.com/attachments/1/2/a.png?ex=1"));
        Assert.False(bot.IsFileAddress("http://cdn.discordapp.com/a.png"));
        Assert.False(bot.IsFileAddress("https://example.com/a.png"));
    }
}
