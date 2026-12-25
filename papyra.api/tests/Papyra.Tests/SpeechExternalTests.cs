using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Papyra.Api.Data;
using Papyra.Api.Storage;
using Papyra.Api.Storage.Speech;
using static Papyra.Tests.JournalEndpointsTests;

namespace Papyra.Tests;

public sealed class SpeechExternalTests : IAsyncLifetime
{
    private const string Key = "sk-test-secret";
    private const string Words = "ask not what your country can do for you";

    private sealed record Call(string Path, string? Auth, string? Model, string? Format, string File, long Bytes);

    private WebApplication _server = null!;
    private string _url = string.Empty;
    private readonly ConcurrentQueue<Call> _calls = new();
    private readonly ConcurrentQueue<int> _statuses = new();

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.WebHost.UseShutdownTimeout(TimeSpan.FromSeconds(1));
        _server = builder.Build();
        _server.Run(async ctx =>
        {
            var form = await ctx.Request.ReadFormAsync();
            var file = form.Files["file"]!;
            _calls.Enqueue(new Call(ctx.Request.Path, ctx.Request.Headers.Authorization.FirstOrDefault(),
                form["model"], form["response_format"], file.FileName, file.Length));
            if (_statuses.TryDequeue(out var status))
            {
                ctx.Response.StatusCode = status;
                return;
            }
            await ctx.Response.WriteAsJsonAsync(new { text = $" {Words} ", usage = new { type = "duration", seconds = 30 } });
        });
        await _server.StartAsync();
        _url = _server.Urls.First();
    }

    public async Task DisposeAsync() => await _server.DisposeAsync();

    private Task With(Func<App, Task> test) => WithAppAsync(app =>
    {
        app.Factory.Services.GetRequiredService<MediaJobQueue>().Backoff = _ => TimeSpan.FromMilliseconds(80);
        app.Factory.Services.GetRequiredService<MediaJobQueue>().Settle = TimeSpan.FromMilliseconds(10);
        return test(app);
    }, services: s =>
    {
        s.RemoveAll<OutboundPolicy>();
        s.AddSingleton(sp => new OutboundPolicy(sp.GetRequiredService<InstanceConfigStore>(), allowLoopback: true));
        CaptureTransportTests.WithoutNotificationDelivery(s);
    }, settings: new Dictionary<string, string> { [SpeechSettings.ExternalFeatureKey] = "true" });

    private Task<HttpResponseMessage> Admin(App app, object body) => app.Client.PutAsJsonAsync("/api/admin/transcription", body);

    private async Task UseExternal(App app, bool metered = false, int cap = 0)
    {
        var res = await Admin(app, new { engine = "external", url = _url + "/v1", key = Key, model = "whisper-1", metered, capMinutes = cap, allowHost = true });
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
    }

    private static Task<HttpResponseMessage> Mine(App app, object body) => app.Client.PutAsJsonAsync("/api/transcription/me", body);

    private async Task Agree(App app)
    {
        var host = (await Status(app)).GetProperty("host").GetString();
        Assert.Equal(HttpStatusCode.NoContent, (await Mine(app, new { writeOut = true, host })).StatusCode);
        await Task.Delay(20);
    }

    private static async Task<JsonElement> Status(App app) =>
        await app.Client.GetFromJsonAsync<JsonElement>("/api/transcription");

    private static byte[] Wav(int seconds)
    {
        var stream = SpeechProbe.Silence(seconds);
        return stream.ToArray();
    }

    private static async Task<string> Upload(App app, string name, byte[] bytes)
    {
        using var form = new MultipartFormDataContent { { new ByteArrayContent(bytes), "file", name } };
        var res = await app.Client.PostAsync("/api/media/upload", form);
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        return (await Json(res)).GetProperty("filename").GetString()!;
    }

    private static Task<HttpResponseMessage> Note(App app, string id, string body, bool secure = false) =>
        app.Client.PutAsJsonAsync($"/api/notes/{id}", new NoteWrite(id, null, null, false, false, body, Secure: secure));

    private static async Task<string?> State(App app, string file) =>
        (await app.Client.GetFromJsonAsync<JsonElement>($"/api/media/{file}/meta")).GetProperty("text").GetString();

    private static async Task<string> Body(App app, string id) =>
        (await app.Client.GetFromJsonAsync<List<Papyra.Api.Models.Note>>("/api/notes"))!.Single(n => n.Id == id).Body;

    private static async Task Until(Func<Task<bool>> done, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!await done() && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.True(await done(), "Timed out waiting for " + what);
    }

    private static Task Becomes(App app, string file, string state) =>
        Until(async () => await State(app, file) == state, $"{file} to be {state}");

    [Fact]
    public Task TheKeyIsKeptSealed_AndNeverComesBack() => With(async app =>
    {
        await UseExternal(app);
        var seen = await app.Client.GetStringAsync("/api/admin/transcription");
        Assert.DoesNotContain(Key, seen);
        Assert.Contains("\"hasKey\":true", seen);
        using var scope = app.Factory.Services.CreateScope();
        var stored = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Settings.AsNoTracking()
            .Where(s => s.Key == SpeechKeys.Key).Select(s => s.Value).SingleAsync();
        Assert.StartsWith(SecretBox.Prefix, stored);

        var key = KeyClient(app, await NewKeyAsync(app, "notes"));
        Assert.Equal(HttpStatusCode.Forbidden, (await key.GetAsync("/api/admin/transcription")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await key.PutAsJsonAsync("/api/transcription/me", new { writeOut = false })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Admin(app, new { engine = "external", url = "", model = "" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Admin(app, new { engine = "cloud" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Admin(app, new { capMinutes = -1 })).StatusCode);
    });

    [Fact]
    public Task NothingLeaves_UntilThePersonAgrees_AndNeverTheirOldRecordingsByItself() => With(async app =>
    {
        var refused = await Admin(app, new { engine = "external", url = _url + "/v1", model = "whisper-1" });
        Assert.Equal("needs_https", (await Json(refused)).GetProperty("code").GetString());
        await UseExternal(app);
        var old = await Upload(app, "old.wav", Wav(1));
        await Note(app, "before", $"![[{old}]]");
        await Task.Delay(600);
        Assert.Empty(_calls);
        Assert.Null(await State(app, old));
        Assert.Equal(HttpStatusCode.Conflict, (await app.Client.PostAsync($"/api/media/{old}/text/transcribe", null)).StatusCode);
        var status = await Status(app);
        Assert.False(status.GetProperty("mine").GetProperty("writeOut").GetBoolean());
        var limits = await app.Client.GetFromJsonAsync<JsonElement>("/api/media/limits");
        Assert.Equal((false, false), (limits.GetProperty("transcription").GetBoolean(), limits.GetProperty("writesOut").GetBoolean()));

        var wrong = await Mine(app, new { writeOut = true, host = "elsewhere.example" });
        Assert.Equal("host_changed", (await Json(wrong)).GetProperty("code").GetString());
        await Task.Delay(1100);
        await Agree(app);
        limits = await app.Client.GetFromJsonAsync<JsonElement>("/api/media/limits");
        Assert.Equal((false, true), (limits.GetProperty("transcription").GetBoolean(), limits.GetProperty("writesOut").GetBoolean()));
        app.Factory.Services.GetRequiredService<MediaJobQueue>().ScanUser(app.Uid);
        await Task.Delay(600);
        Assert.Empty(_calls);
        Assert.Equal("available", await State(app, old));

        var fresh = await Upload(app, "fresh.wav", Wav(2));
        await Note(app, "after", $"![[{fresh}]]");
        await Becomes(app, fresh, "transcript");
        var call = Assert.Single(_calls);
        Assert.Equal(("/v1/audio/transcriptions", $"Bearer {Key}", "whisper-1", "json", fresh), (call.Path, call.Auth, call.Model, call.Format, call.File));
        await Until(async () => (await Body(app, "after")).Contains($"> [Transcription]: {Words}"), "the words in the note");

        Assert.Equal(HttpStatusCode.Accepted, (await app.Client.PostAsync($"/api/media/{old}/text/transcribe", null)).StatusCode);
        await Becomes(app, old, "transcript");
        Assert.Equal(2, _calls.Count);

        Assert.True((await Admin(app, new { url = _url.Replace("127.0.0.1", "localhost") + "/v1", allowHost = true })).IsSuccessStatusCode);
        Assert.False((await Status(app)).GetProperty("mine").GetProperty("writeOut").GetBoolean());
        var later = await Upload(app, "later.wav", Wav(1));
        await Note(app, "moved", $"![[{later}]]");
        await Task.Delay(600);
        Assert.Equal(2, _calls.Count);
    });

    [Fact]
    public Task LockedNotesAreNeverSent_AndSwitchingOffStops() => With(async app =>
    {
        await UseExternal(app);
        await Agree(app);
        var locked = await Upload(app, "locked.wav", Wav(1));
        await Note(app, "vault", $"![[{locked}]]", secure: true);
        await Task.Delay(700);
        Assert.Empty(_calls);

        Assert.Equal(HttpStatusCode.NoContent, (await Mine(app, new { writeOut = false })).StatusCode);
        var off = await Upload(app, "off.wav", Wav(1));
        await Note(app, "off", $"![[{off}]]");
        await Task.Delay(500);
        await Agree(app);
        await Admin(app, new { engine = "off" });
        var none = await Upload(app, "none.wav", Wav(1));
        await Note(app, "none", $"![[{none}]]");
        await Task.Delay(500);
        Assert.Empty(_calls);
        Assert.Null(await State(app, none));
    });

    [Fact]
    public Task TheMonthlyCap_HoldsOnlyForAMeteredService() => With(async app =>
    {
        await UseExternal(app, metered: true, cap: 1);
        await Agree(app);
        var first = await Upload(app, "first.wav", Wav(50));
        await Note(app, "one", $"![[{first}]]");
        await Becomes(app, first, "transcript");
        var usage = (await Status(app)).GetProperty("usage");
        Assert.Equal((1, 1), (usage.GetProperty("usedMinutes").GetInt32(), usage.GetProperty("capMinutes").GetInt32()));

        var second = await Upload(app, "second.wav", Wav(20));
        await Note(app, "two", $"![[{second}]]");
        await Becomes(app, second, "limit");
        Assert.Single(_calls);
        Assert.DoesNotContain("[Transcription]", await Body(app, "two"));

        await Admin(app, new { metered = false });
        Assert.Equal(JsonValueKind.Null, (await Status(app)).GetProperty("usage").ValueKind);
        Assert.Equal(HttpStatusCode.Accepted, (await app.Client.PostAsync($"/api/media/{second}/text/transcribe", null)).StatusCode);
        await Becomes(app, second, "transcript");
        Assert.Equal(2, _calls.Count);
    });

    [Theory]
    [InlineData(401)]
    [InlineData(413)]
    [InlineData(400)]
    public Task ARefusal_IsNotRetried(int status) => With(async app =>
    {
        await UseExternal(app);
        await Agree(app);
        _statuses.Enqueue(status);
        var file = await Upload(app, "a.wav", Wav(1));
        await Note(app, "a", $"![[{file}]]");
        await Becomes(app, file, "failed");
        await Task.Delay(500);
        Assert.Single(_calls);
    });

    [Fact]
    public Task ABusyOrBrokenService_IsTriedAgain() => With(async app =>
    {
        await UseExternal(app);
        await Agree(app);
        _statuses.Enqueue(429);
        _statuses.Enqueue(503);
        var file = await Upload(app, "a.wav", Wav(1));
        await Note(app, "a", $"![[{file}]]");
        await Becomes(app, file, "transcript");
        Assert.Equal(3, _calls.Count);
    });

    [Fact]
    public Task TheTestButton_SendsAShortClip_AndSaysWhatWasWrong() => With(async app =>
    {
        async Task<(bool, string?)> Try(object body)
        {
            var res = await Json(await app.Client.PostAsJsonAsync("/api/admin/transcription/test", body));
            return (res.GetProperty("ok").GetBoolean(), res.TryGetProperty("code", out var c) ? c.GetString() : null);
        }

        Assert.Equal((true, null), await Try(new { url = _url + "/v1", key = "typed", model = "m", allowHost = true }));
        var sent = Assert.Single(_calls);
        Assert.Equal(("Bearer typed", "test.wav", 64_044L), (sent.Auth, sent.File, sent.Bytes));
        _statuses.Enqueue(401);
        Assert.Equal((false, "key"), await Try(new { url = _url + "/v1", model = "m" }));
        Assert.Equal((false, "unreachable"), await Try(new { url = "http://127.0.0.1:1/v1", model = "m", allowHost = true }));

        await UseExternal(app);
        Assert.Equal((true, null), await Try(new { url = _url.Replace("127.0.0.1", "localhost") + "/v1", model = "m", allowHost = true }));
        Assert.Null(_calls.Last().Auth);
    });

    [Fact]
    public Task AJournalRecording_IsAddedToTheDay_OnlyIfAsked() => With(async app =>
    {
        await UseExternal(app);
        await Agree(app);
        var first = await Upload(app, "first.wav", Wav(1));
        Assert.True((await PutDay(app.Client, app.Today, new { body = $"![[{first}]]" })).IsSuccessStatusCode);
        await Becomes(app, first, "transcript");
        await Task.Delay(300);
        Assert.DoesNotContain("Transcript:", await File.ReadAllTextAsync(app.FileFor(app.Today)));

        Assert.Equal(HttpStatusCode.NoContent, (await Mine(app, new { addAutomatically = true })).StatusCode);
        var second = await Upload(app, "second.wav", Wav(1));
        Assert.True((await PutDay(app.Client, app.Today, new { body = $"![[{first}]]\n\n![[{second}]]" })).IsSuccessStatusCode);
        await Until(async () => (await File.ReadAllTextAsync(app.FileFor(app.Today))).Contains($"*Transcript: {Words}*"), "the day");
    });

    [Fact]
    public Task WithTheServersOwnEngine_APersonCanStillSayNo() => With(async app =>
    {
        Assert.True((await Status(app)).GetProperty("mine").GetProperty("writeOut").GetBoolean());
        Assert.Equal(HttpStatusCode.NoContent, (await Mine(app, new { writeOut = false })).StatusCode);
        Assert.False((await Status(app)).GetProperty("mine").GetProperty("writeOut").GetBoolean());
        Assert.Equal("local", (await Status(app)).GetProperty("engine").GetString());
    });

    [Theory]
    [InlineData("2026-12-31T20:00:00Z", "Asia/Kolkata", "2027-01")]
    [InlineData("2026-12-31T20:00:00Z", null, "2026-12")]
    [InlineData("2027-01-01T03:00:00Z", "America/New_York", "2026-12")]
    [InlineData("2027-01-01T03:00:00Z", "Not/AZone", "2027-01")]
    public void TheMonth_IsThePersonsOwn(string now, string? zone, string month)
        => Assert.Equal(month, SpeechUsageStore.Month(DateTimeOffset.Parse(now), zone));

    [Fact]
    public void ARecordingsLength_IsReadFromItsHeader()
    {
        var path = Path.Combine(Path.GetTempPath(), $"papyra-{Guid.NewGuid():N}.wav");
        File.WriteAllBytes(path, Wav(7));
        Assert.Equal(7, AudioTranscriptionService.WavSeconds(path));
        File.WriteAllBytes(path, [1, 2, 3]);
        Assert.Null(AudioTranscriptionService.WavSeconds(path));
        File.Delete(path);
    }

    [Fact]
    public void AnAddress_WithOrWithoutTheFullPath_Works()
    {
        Assert.Equal("https://api.openai.com/v1/audio/transcriptions", new ExternalEndpoint("https://api.openai.com/v1", null, "m").Target.ToString());
        Assert.Equal("https://x.test/audio/transcriptions", new ExternalEndpoint("https://x.test/audio/transcriptions", null, "m").Target.ToString());
        Assert.DoesNotContain("secret", new ExternalEndpoint("https://x.test", "secret", "m").ToString());
    }
}
