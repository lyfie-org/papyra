using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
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

public sealed class CaptureTransportTests : IAsyncLifetime
{
    private const string BotToken = "123456:SECRET-bot-token";
    private const string Topic = "papyra-abcdefghijklmnop";
    private const string ServerToken = "tk_server_secret";

    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private sealed record Call(string Method, JsonElement Body);

    private sealed record Publish(string Topic, string Body, string? Actions, string? Auth);

    private WebApplication _server = null!;
    private string _url = string.Empty;
    private readonly ConcurrentQueue<Call> _telegram = new();
    private readonly ConcurrentQueue<string> _updates = new();
    private string _filePath = "photos/1.jpg";
    private readonly ConcurrentQueue<Publish> _published = new();
    private readonly ConcurrentQueue<(string Topic, string Since, string? Auth)> _subscriptions = new();
    private readonly ConcurrentQueue<string> _downloads = new();
    private Channel<string?> _stream = Channel.CreateUnbounded<string?>();
    private int _nextId;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.WebHost.UseShutdownTimeout(TimeSpan.FromSeconds(1));
        _server = builder.Build();
        _server.Run(Serve);
        await _server.StartAsync();
        _url = _server.Urls.First();
    }

    public async Task DisposeAsync()
    {
        _stream.Writer.TryComplete();
        await _server.DisposeAsync();
    }

    private async Task Serve(HttpContext ctx)
    {
        var path = ctx.Request.Path.Value!;
        if (path.StartsWith("/file/", StringComparison.Ordinal))
        {
            _downloads.Enqueue(path);
            await ctx.Response.Body.WriteAsync(path.EndsWith(".oga", StringComparison.Ordinal) ? AudioSamples.Tone : Png);
            return;
        }
        if (path.StartsWith("/bot", StringComparison.Ordinal))
        {
            var method = path[(path.LastIndexOf('/') + 1)..];
            using var body = await JsonDocument.ParseAsync(ctx.Request.Body);
            _telegram.Enqueue(new Call(method, body.RootElement.Clone()));
            var result = method switch
            {
                "getUpdates" => "[" + string.Join(',', Drain(_updates)) + "]",
                "getFile" => JsonSerializer.Serialize(new { file_path = _filePath }),
                _ => "true",
            };
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync($$"""{"ok":true,"result":{{result}}}""");
            return;
        }

        if (path == "/v1/audio/transcriptions")
        {
            await ctx.Request.ReadFormAsync();
            await ctx.Response.WriteAsJsonAsync(new { text = "water the garden\non Friday" });
            return;
        }

        var auth = ctx.Request.Headers.Authorization.FirstOrDefault();
        if (ctx.Request.Method == "GET" && path.EndsWith("/json", StringComparison.Ordinal))
        {
            var channel = _stream;
            _subscriptions.Enqueue((path.Split('/')[1], ctx.Request.Query["since"].ToString(), auth));
            await ctx.Response.WriteAsync("{\"event\":\"open\"}\n");
            await ctx.Response.Body.FlushAsync();
            try
            {
                await foreach (var line in channel.Reader.ReadAllAsync(ctx.RequestAborted))
                {
                    if (line is null) return;
                    await ctx.Response.WriteAsync(line + "\n");
                    await ctx.Response.Body.FlushAsync();
                }
            }
            catch (OperationCanceledException) { }
            return;
        }

        using var reader = new StreamReader(ctx.Request.Body);
        _published.Enqueue(new Publish(path.TrimStart('/'), await reader.ReadToEndAsync(),
            ctx.Request.Headers["Actions"].FirstOrDefault(), auth));
        await ctx.Response.WriteAsync("{}");
    }

    private static IEnumerable<string> Drain(ConcurrentQueue<string> queue)
    {
        while (queue.TryDequeue(out var item)) yield return item;
    }

    private readonly ConcurrentQueue<string> _logged = new();

    internal sealed class Warnings(ConcurrentQueue<string> into) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format)
        {
            if (IsEnabled(level)) into.Enqueue($"{format(state, error)} {error?.GetType().Name}");
        }

        public void Dispose() { }
    }

    internal static void WithoutNotificationDelivery(IServiceCollection services)
    {
        var worker = services.Single(d => d.ServiceType == typeof(IHostedService)
            && d.ImplementationFactory?.Method.ReturnType == typeof(ChannelDeliveryService));
        services.Remove(worker);
    }

    private Task With(Func<App, Task> test) => WithAppAsync(test, services: s =>
    {
        s.AddSingleton<ILoggerProvider>(new Warnings(_logged));
        s.RemoveAll<OutboundPolicy>();
        s.AddSingleton(sp => new OutboundPolicy(sp.GetRequiredService<InstanceConfigStore>(), allowLoopback: true));
        WithoutNotificationDelivery(s);
        s.RemoveAll<TelegramApi>();
        s.AddSingleton(sp => new TelegramApi(sp.GetRequiredService<OutboundPolicy>()) { BaseUrl = _url });
        foreach (var poller in s.Where(d => d.ImplementationType == typeof(TelegramPoller)).ToList()) s.Remove(poller);
    }, settings: new Dictionary<string, string> { [Papyra.Api.Storage.Speech.SpeechSettings.ExternalFeatureKey] = "true" });

    private async Task SetUpServices(App app)
    {
        await app.Factory.Services.GetRequiredService<InstanceConfigStore>().SetAsync(new Dictionary<string, string?>
        {
            [ChannelKeys.Enabled(NotificationCatalog.Telegram)] = "true",
            [ChannelKeys.TelegramBotToken] = BotToken,
            [ChannelKeys.TelegramBotUsername] = "PapyraBot",
            [ChannelKeys.Enabled(NotificationCatalog.Ntfy)] = "true",
            [ChannelKeys.NtfyServer] = _url,
            [ChannelKeys.NtfyToken] = ServerToken,
        });
    }

    private static async Task Link(App app, string channel, string handle = "", string? topic = null)
    {
        using var scope = app.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.ChannelDestinations.Add(new ChannelDestination
        {
            UserId = int.Parse(app.Uid), Channel = channel, Kind = channel == NotificationCatalog.Ntfy ? "topic" : "chat",
            Handle = handle, SecretSealed = scope.ServiceProvider.GetRequiredService<SecretBox>().Seal(topic),
            Label = channel, Verified = true, Enabled = true, CreatedUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private static Task<HttpResponseMessage> Switch(App app, string channel, bool accept, string? target = null) =>
        app.Client.PutAsJsonAsync($"/api/capture/{channel}", new { accept, target });

    private static async Task<List<Note>> Notes(App app) => (await app.Client.GetFromJsonAsync<List<Note>>("/api/notes"))!;

    private static async Task<string> Inbox(App app) =>
        (await Notes(app)).Single(n => n.Title == CaptureRouter.InboxTitle).Body.Replace("\r\n", "\n");

    private async Task Until(Func<bool> done, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(40);
        while (!done() && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.True(done(), $"Timed out waiting for {what}. Subscriptions: {_subscriptions.Count}, replies: {_published.Count}. "
            + $"Warnings: {string.Join(" | ", _logged.TakeLast(8))}");
    }

    private int _updateId = 100;

    private void Update(string kind, object value) =>
        _updates.Enqueue($$"""{"update_id":{{++_updateId}},"{{kind}}":{{JsonSerializer.Serialize(value)}}}""");

    private static object Chat(long id, string type = "private") => new { id, type };

    private async Task Poll(App app) =>
        Assert.Equal(PollResult.Ok, await app.Factory.Services.GetRequiredService<TelegramLinker>().PollOnceAsync(default));

    private List<string> Said() =>
        _telegram.Where(c => c.Method == "sendMessage").Select(c => c.Body.GetProperty("text").GetString()!).ToList();

    [Fact]
    public Task Telegram_ALinkedChatSavesOnlyOnceSwitchedOn_AndUndoWorksFromTheButton() => With(async app =>
    {
        await SetUpServices(app);
        await Link(app, NotificationCatalog.Telegram, "42");

        Update("message", new { chat = Chat(42), text = "too early" });
        await Poll(app);
        Assert.Equal([CaptureCopy.Off], Said());
        Assert.Empty(await Notes(app));

        Assert.Equal(HttpStatusCode.NoContent, (await Switch(app, "telegram", true)).StatusCode);
        Update("message", new { chat = Chat(42), text = "remember the keys" });
        await Poll(app);
        Assert.Equal("remember the keys\n", await Inbox(app));
        var sent = _telegram.Last(c => c.Method == "sendMessage").Body;
        Assert.Equal(CaptureCopy.InboxAdded, sent.GetProperty("text").GetString());
        var undo = sent.GetProperty("reply_markup").GetProperty("inline_keyboard")[0][0].GetProperty("callback_data").GetString()!;
        Assert.StartsWith("u:", undo);

        Update("callback_query", new { id = "cb1", data = undo, message = new { message_id = 7, chat = Chat(42) } });
        await Poll(app);
        Assert.Equal("", (await Inbox(app)).Trim());
        Assert.Equal("cb1", _telegram.Single(c => c.Method == "answerCallbackQuery").Body.GetProperty("callback_query_id").GetString());
        var edited = _telegram.Single(c => c.Method == "editMessageText").Body;
        Assert.Equal((7, CaptureCopy.Undone), (edited.GetProperty("message_id").GetInt32(), edited.GetProperty("text").GetString()));

        var offsets = _telegram.Where(c => c.Method == "getUpdates").Select(c => c.Body.GetProperty("offset").GetInt64()).ToList();
        Assert.Equal([0, 102, 103], offsets);
        Assert.Contains("callback_query", _telegram.First(c => c.Method == "getUpdates").Body.GetProperty("allowed_updates").ToString());
    });

    [Fact]
    public Task Telegram_StrangersAndGroupsGetNothing_AndCannotUndo() => With(async app =>
    {
        await SetUpServices(app);
        await Link(app, NotificationCatalog.Telegram, "42");
        await Switch(app, "telegram", true);
        Update("message", new { chat = Chat(42), text = "mine" });
        await Poll(app);
        var undo = "u:" + app.Factory.Services.GetRequiredService<CaptureHistory>().Recent(app.Uid).Single().Id;
        var before = Said().Count;

        Update("message", new { chat = Chat(999), text = "let me in" });
        Update("message", new { chat = Chat(999), photo = new[] { new { file_id = "x", file_size = 10 } } });
        Update("message", new { chat = Chat(42, "group"), text = "group talk" });
        Update("callback_query", new { id = "cb2", data = undo, message = new { message_id = 1, chat = Chat(999) } });
        await Poll(app);

        Assert.Equal(before, Said().Count);
        Assert.Equal("mine\n", await Inbox(app));
        Assert.DoesNotContain(_telegram, c => c.Method is "getFile" or "editMessageText");
    });

    [Fact]
    public Task Telegram_PicturesAreFetchedOnlyWhenWanted_AndOtherThingsAreTurnedDown() => With(async app =>
    {
        await SetUpServices(app);
        await Link(app, NotificationCatalog.Telegram, "42");
        var photo = new[] { new { file_id = "small", file_size = 100 }, new { file_id = "big", file_size = 5000 }, new { file_id = "huge", file_size = 50_000_000 } };

        Update("message", new { chat = Chat(42), photo, caption = "the gate" });
        await Poll(app);
        Assert.DoesNotContain(_telegram, c => c.Method == "getFile");
        Assert.Empty(_downloads);

        await Switch(app, "telegram", true);
        Update("message", new { chat = Chat(42), photo, caption = "the gate" });
        await Poll(app);
        Assert.Equal("big", _telegram.Single(c => c.Method == "getFile").Body.GetProperty("file_id").GetString());
        Assert.Equal($"/file/bot{BotToken}/photos/1.jpg", Assert.Single(_downloads));
        var body = await Inbox(app);
        Assert.Single(MediaRefParser.Extract(body));
        Assert.Contains("the gate", body);

        Update("message", new { chat = Chat(42), audio = new { file_id = "song" } });
        await Poll(app);
        Assert.Equal(CaptureCopy.Unsupported, Said().Last());

        Update("message", new { chat = Chat(42), voice = new { file_id = "v" } });
        await Poll(app);
        Assert.Equal(CaptureCopy.VoiceFailed, Said().Last());

        var downloads = _downloads.Count;
        _filePath = "../../etc/passwd";
        Update("message", new { chat = Chat(42), document = new { file_id = "d", mime_type = "image/png", file_name = "scan.png" } });
        await Poll(app);
        Assert.Equal(CaptureCopy.PhotoFailed, Said().Last());
        Assert.Equal(downloads, _downloads.Count);
    });

    private void Send(object message) => _stream.Writer.TryWrite(JsonSerializer.Serialize(message));

    private object Message(string text, object? attachment = null) =>
        new { id = $"m{++_nextId}", @event = "message", topic = Topic + "-in", message = text, attachment };

    private async Task<Publish> Reply(int number)
    {
        await Until(() => _published.Count >= number, $"reply {number}");
        return _published.ElementAt(number - 1);
    }

    [Fact]
    public Task Ntfy_ListensOnlyWhileSwitchedOn_SavesRepliesAndUndoes() => With(async app =>
    {
        await SetUpServices(app);
        await Link(app, NotificationCatalog.Ntfy, topic: Topic);
        await Task.Delay(300);
        Assert.Empty(_subscriptions);

        await Switch(app, "ntfy", true);
        await Until(() => !_subscriptions.IsEmpty, "a subscription");
        var (topic, since, auth) = _subscriptions.First();
        Assert.Equal((Topic + "-in", $"Bearer {ServerToken}"), (topic, auth));
        Assert.True(long.Parse(since) >= DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60);

        Send(new { @event = "keepalive" });
        Send(Message("from the watch"));
        var reply = await Reply(1);
        Assert.Equal((Topic, CaptureCopy.InboxAdded, $"Bearer {ServerToken}"), (reply.Topic, reply.Body, reply.Auth));
        Assert.Equal("from the watch\n", await Inbox(app));
        Assert.StartsWith($"http, Undo, {_url}/{Topic}-in, body=u:", reply.Actions);
        Assert.DoesNotContain(ServerToken, reply.Actions);

        Send(Message(reply.Actions!.Split("body=")[1].Split(',')[0]));
        Assert.Equal(CaptureCopy.Undone, (await Reply(2)).Body);
        Assert.Equal("", (await Inbox(app)).Trim());

        var ours = new { name = "IMG.png", url = $"{_url}/file/abc.png", type = "image/png" };
        Send(Message("You received a file: IMG.png", ours));
        await Reply(3);
        var body = await Inbox(app);
        Assert.Single(MediaRefParser.Extract(body));
        Assert.DoesNotContain("received a file", body);

        Send(Message("look", new { name = "x.png", url = "http://example.invalid/x.png", type = "image/png" }));
        Assert.Equal(CaptureCopy.Unsupported, (await Reply(4)).Body);
        Assert.Single(_downloads);

        var settings = app.Factory.Services.GetRequiredService<CaptureSettingsStore>();
        await Until(() => settings.Read(app.Uid).NtfyCursor == $"m{_nextId}", "the cursor");
        var old = _stream;
        _stream = Channel.CreateUnbounded<string?>();
        old.Writer.TryWrite(null);
        await Until(() => _subscriptions.Count >= 2, "a reconnect");
        Assert.Equal($"m{_nextId}", _subscriptions.Last().Since);
        Send(new { id = "m1", @event = "message", message = "from the watch" });
        Send(new { id = "m3", @event = "message", message = "You received a file: IMG.png", attachment = ours });
        await Task.Delay(500);
        Assert.Equal(4, _published.Count);
        Assert.Single(_downloads);

        await Switch(app, "ntfy", false);
        await Until(() => settings.Read(app.Uid).NtfyCursor is null, "the stream to close");
        Send(Message("after switching off"));
        await Task.Delay(500);
        Assert.Equal(4, _published.Count);
        Assert.DoesNotContain("after switching off", await Inbox(app));
    });

    [Fact]
    public Task Settings_RefuseWhatCannotWork_AndShowWhatWasAdded() => With(async app =>
    {
        async Task<string?> Code(HttpResponseMessage response)
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            return (await Json(response)).GetProperty("code").GetString();
        }

        Assert.Equal("off", await Code(await Switch(app, "telegram", true)));
        await SetUpServices(app);
        Assert.Equal("not_linked", await Code(await Switch(app, "telegram", true)));
        await Link(app, NotificationCatalog.Ntfy, topic: "short");
        Assert.Equal("topic_unsuitable", await Code(await Switch(app, "ntfy", true)));
        Assert.Equal(HttpStatusCode.NotFound, (await Switch(app, "email", true)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Switch(app, "telegram", false, "elsewhere")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await app.Client.PutAsJsonAsync("/api/capture/telegram", new { todoNoteId = "nope" })).StatusCode);

        var key = KeyClient(app, await NewKeyAsync(app, "notes"));
        Assert.Equal(HttpStatusCode.Forbidden, (await key.PutAsJsonAsync("/api/capture/telegram", new { accept = false })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await key.GetAsync("/api/capture")).StatusCode);

        await Link(app, NotificationCatalog.Telegram, "42");
        Assert.Equal(HttpStatusCode.NoContent, (await Switch(app, "telegram", true, CaptureTargets.Journal)).StatusCode);
        Update("message", new { chat = Chat(42), text = "a line for today" });
        await Poll(app);

        var view = await app.Client.GetFromJsonAsync<JsonElement>("/api/capture");
        var telegram = view.GetProperty("channels").EnumerateArray().Single(c => c.GetProperty("channel").GetString() == "telegram");
        Assert.True(telegram.GetProperty("accept").GetBoolean());
        Assert.Equal("journal", telegram.GetProperty("target").GetString());
        var ntfy = view.GetProperty("channels").EnumerateArray().Single(c => c.GetProperty("channel").GetString() == "ntfy");
        Assert.Equal("topic_unsuitable", ntfy.GetProperty("problem").GetString());
        var recent = Assert.Single(telegram.GetProperty("recent").EnumerateArray());
        Assert.Empty(ntfy.GetProperty("recent").EnumerateArray());
        Assert.Equal("journal", recent.GetProperty("where").GetString());
        Assert.True(recent.GetProperty("canUndo").GetBoolean());
        Assert.False(recent.TryGetProperty("added", out _));

        var undone = await Json(await app.Client.PostAsync($"/api/capture/{recent.GetProperty("id").GetString()}/undo", null));
        Assert.True(undone.GetProperty("ok").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, (await app.Client.PostAsync("/api/capture/ffffffffffff/undo", null)).StatusCode);
    });

    private async Task TranscribeHere(App app)
    {
        app.Factory.Services.GetRequiredService<MediaJobQueue>().Settle = TimeSpan.FromMilliseconds(10);
        Assert.True((await app.Client.PutAsJsonAsync("/api/admin/transcription",
            new { engine = "external", url = _url + "/v1", model = "m", allowHost = true })).IsSuccessStatusCode);
        var host = new Uri(_url).Authority;
        Assert.True((await app.Client.PutAsJsonAsync("/api/transcription/me", new { writeOut = true, host })).IsSuccessStatusCode);
    }

    private static async Task Eventually(Func<Task<bool>> done, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!await done() && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.True(await done(), "Timed out waiting for " + what);
    }

    [Fact]
    public Task Telegram_AVoiceMessage_IsKept_WrittenOutUnderIt_AndUndoneWhole() => With(async app =>
    {
        await SetUpServices(app);
        await Link(app, NotificationCatalog.Telegram, "42");
        await Switch(app, "telegram", true);
        await TranscribeHere(app);
        _filePath = "voice/file_1.oga";

        Update("message", new { chat = Chat(42), text = "before" });
        Update("message", new { chat = Chat(42), voice = new { file_id = "v1", file_size = 2000 }, caption = "garden" });
        await Poll(app);
        Assert.Equal(CaptureCopy.VoiceInbox + CaptureCopy.VoiceWritingOut, Said().Last());
        var undo = _telegram.Last(c => c.Method == "sendMessage").Body.GetProperty("reply_markup")
            .GetProperty("inline_keyboard")[0][0].GetProperty("callback_data").GetString()!;
        Update("message", new { chat = Chat(42), text = "after" });
        await Poll(app);

        await Eventually(async () => (await Inbox(app)).Contains("[Transcription]"), "the words");
        var body = await Inbox(app);
        Assert.Matches(@"before\n\ngarden\n\n!\[\[chat-voice-[0-9a-f]{8}\.opus\]\]\n\n> \[Transcription\]: water the garden on Friday\n\nafter", body);

        Update("callback_query", new { id = "cb", data = undo, message = new { message_id = 3, chat = Chat(42) } });
        await Poll(app);
        Assert.Equal("before\n\nafter", (await Inbox(app)).Trim());
    });

    [Fact]
    public Task Telegram_AVoiceMessage_ForTheJournal_GetsItsWordsInTheDay() => With(async app =>
    {
        await SetUpServices(app);
        await Link(app, NotificationCatalog.Telegram, "42");
        await Switch(app, "telegram", true, CaptureTargets.Journal);
        await TranscribeHere(app);
        _filePath = "voice/file_2.oga";

        Update("message", new { chat = Chat(42), voice = new { file_id = "v2" } });
        await Poll(app);
        Assert.Equal(CaptureCopy.VoiceJournal + CaptureCopy.VoiceWritingOut, Said().Last());
        await Eventually(async () => (await File.ReadAllTextAsync(app.FileFor(app.Today))).Contains("*Transcript: water the garden on Friday*"), "the day");
        var undo = "u:" + app.Factory.Services.GetRequiredService<CaptureHistory>().Recent(app.Uid).First().Id;

        Update("callback_query", new { id = "cb", data = undo, message = new { message_id = 4, chat = Chat(42) } });
        await Poll(app);
        var day = await File.ReadAllTextAsync(app.FileFor(app.Today));
        Assert.DoesNotContain("chat-voice", day);
        Assert.DoesNotContain("Transcript", day);
    });

    [Fact]
    public Task Telegram_AVoiceMessage_IsStillKept_WhenNothingWritesItOut() => With(async app =>
    {
        await SetUpServices(app);
        await Link(app, NotificationCatalog.Telegram, "42");
        await Switch(app, "telegram", true);
        _filePath = "voice/file_3.oga";

        Update("message", new { chat = Chat(42), voice = new { file_id = "v3" } });
        await Poll(app);
        Assert.Equal(CaptureCopy.VoiceInbox, Said().Last());
        var name = Assert.Single(MediaRefParser.Extract(await Inbox(app)));
        Assert.Equal(AudioSamples.Tone, await File.ReadAllBytesAsync(Path.Combine(app.Dir, "users", app.Uid, "media", name)));

        var before = _downloads.Count;
        Update("message", new { chat = Chat(42), voice = new { file_id = "v4", file_size = 30_000_000 } });
        await Poll(app);
        Assert.Equal(CaptureCopy.Unsupported, Said().Last());
        Assert.Equal(before, _downloads.Count);
    });

    [Theory]
    [InlineData("short", false)]
    [InlineData("papyra-abcdefghijklmnop", true)]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", false)]
    public void ATopic_MustBeHardToGuess_AndLeaveRoomForTheSuffix(string topic, bool fits)
        => Assert.Equal(fits, NtfyInbox.TopicFits(topic));
}
