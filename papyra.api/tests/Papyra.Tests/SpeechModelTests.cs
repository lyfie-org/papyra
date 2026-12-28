using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Papyra.Api.Storage;
using Papyra.Api.Storage.Speech;
using static Papyra.Tests.JournalEndpointsTests;

namespace Papyra.Tests;

public sealed class SpeechModelTests : IAsyncLifetime
{
    private const string Pw = "correct-horse-battery";
    private static readonly byte[] First = RandomNumberGenerator.GetBytes(300_000);
    private static readonly byte[] Second = RandomNumberGenerator.GetBytes(120_000);

    private static SpeechModel Model(string id, byte[] bytes) =>
        new(id, $"ggml-{id}.bin", bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)));

    private static readonly SpeechModel[] Catalog = [Model("one", First), Model("two", Second)];

    private sealed class Probe : ISpeechProbe
    {
        public ConcurrentQueue<string> Asked { get; } = new();
        public volatile bool Works = true;

        public Task<bool> WorksAsync(string modelPath, CancellationToken ct)
        {
            Asked.Enqueue(modelPath);
            return Task.FromResult(Works);
        }
    }

    private sealed class Env(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private WebApplication _server = null!;
    private string _url = string.Empty;
    private string _dir = string.Empty;
    private ServiceProvider _services = null!;
    private readonly Probe _probe = new();
    private readonly ConcurrentQueue<(string File, long From)> _asked = new();
    private volatile Func<HttpContext, byte[], long, Task>? _serve;

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), "papyra-speech-" + Guid.NewGuid().ToString("N"));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton<SecretBox>();
        services.AddSingleton<InstanceConfigStore>();
        _services = services.BuildServiceProvider();

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.WebHost.UseShutdownTimeout(TimeSpan.FromSeconds(1));
        _server = builder.Build();
        _server.Run(async ctx =>
        {
            var file = ctx.Request.Path.Value!.Split('/').Last();
            var from = ctx.Request.Headers.Range.FirstOrDefault() is { } range ? long.Parse(range.Split('=')[1].TrimEnd('-')) : 0;
            _asked.Enqueue((ctx.Request.Path.Value!.TrimStart('/'), from));
            var bytes = file == Catalog[0].File ? First : Second;
            if (_serve is { } custom) await custom(ctx, bytes, from);
            else await Send(ctx, bytes, from, bytes.Length);
        });
        await _server.StartAsync();
        _url = _server.Urls.First();
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        await _services.DisposeAsync();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static async Task Send(HttpContext ctx, byte[] bytes, long from, long upTo)
    {
        if (from > 0)
        {
            ctx.Response.StatusCode = 206;
            ctx.Response.Headers.ContentRange = $"bytes {from}-{bytes.Length - 1}/{bytes.Length}";
        }
        await ctx.Response.Body.WriteAsync(bytes.AsMemory((int)from, (int)(upTo - from)));
    }

    private static async Task Stall(HttpContext ctx, byte[] bytes, long from)
    {
        await Send(ctx, bytes, from, bytes.Length / 2);
        await ctx.Response.Body.FlushAsync();
        try { await Task.Delay(Timeout.InfiniteTimeSpan, ctx.RequestAborted); }
        catch (OperationCanceledException) { }
    }

    private SpeechModelService New(string? configured = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Papyra:DataDir"] = _dir,
            ["Whisper:ModelUrl"] = _url + "/models",
            ["Whisper:ModelPath"] = configured,
        }).Build();
        var outbound = new OutboundPolicy(_services.GetRequiredService<InstanceConfigStore>(), allowLoopback: true);
        return new SpeechModelService(config, new Env(_dir), outbound, _probe, NullLogger<SpeechModelService>.Instance)
        {
            Catalog = Catalog,
            Backoff = TimeSpan.FromMilliseconds(20),
        };
    }

    private async Task<SpeechModelService> Started(string? configured = null)
    {
        var service = New(configured);
        await service.StartAsync(default);
        await Until(() => service.Status.State != SpeechStates.Checking, "the start-up check");
        return service;
    }

    private static async Task Until(Func<bool> done, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!done() && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.True(done(), "Timed out waiting for " + what);
    }

    private static Task Settled(SpeechModelService service) =>
        Until(() => service.Status.State != SpeechStates.Downloading, "the download to finish");

    private string Models => Path.Combine(_dir, ".papyra", "models");

    private string[] Files => Directory.Exists(Models)
        ? Directory.GetFiles(Models).Select(Path.GetFileName).Where(f => f != "state.json").Order().ToArray()!
        : [];

    [Fact]
    public async Task Downloads_Checks_AndSwitchesOn()
    {
        var service = await Started();
        var ready = new List<bool>();
        service.Ready += ready.Add;
        Assert.Equal(SpeechStates.Off, service.Status.State);
        Assert.Null(service.ModelPath);

        Assert.Equal(SpeechStart.Started, service.Start("one"));
        await Settled(service);

        Assert.Equal((SpeechStates.Ready, "one", "one"), (service.Status.State, service.Status.Model, service.Status.Active));
        Assert.Equal(First, await File.ReadAllBytesAsync(service.ModelPath!));
        Assert.Equal(service.ModelPath, Assert.Single(_probe.Asked));
        Assert.Equal([false], ready);
        Assert.Equal(("models/ggml-one.bin", 0L), Assert.Single(_asked));
        Assert.Equal(["ggml-one.bin"], Files);
    }

    [Fact]
    public async Task ACutConnection_PicksUpWhereItStopped()
    {
        var service = await Started();
        var cut = 0;
        _serve = async (ctx, bytes, from) =>
        {
            if (Interlocked.Increment(ref cut) == 1)
            {
                ctx.Response.ContentLength = bytes.Length;
                await Send(ctx, bytes, 0, 100_000);
                await ctx.Response.Body.FlushAsync();
                ctx.Abort();
                return;
            }
            await Send(ctx, bytes, from, bytes.Length);
        };

        service.Start("one");
        await Settled(service);

        Assert.Equal(SpeechStates.Ready, service.Status.State);
        Assert.Equal(First, await File.ReadAllBytesAsync(service.ModelPath!));
        Assert.Equal(2, _asked.Count);
        Assert.InRange(_asked.Last().From, 1, 100_000);
    }

    [Fact]
    public async Task FollowsARedirect_KeepingItsPlace()
    {
        Directory.CreateDirectory(Models);
        await File.WriteAllBytesAsync(Path.Combine(Models, "ggml-one.bin.part"), First[..1000]);
        var service = await Started();
        _serve = (ctx, bytes, from) =>
        {
            if (!ctx.Request.Path.Value!.StartsWith("/cdn/", StringComparison.Ordinal))
            {
                ctx.Response.Redirect("/cdn/" + Catalog[0].File);
                return Task.CompletedTask;
            }
            return Send(ctx, bytes, from, bytes.Length);
        };

        service.Start("one");
        await Settled(service);

        Assert.Equal(SpeechStates.Ready, service.Status.State);
        Assert.Equal([1000L, 1000L], _asked.Select(a => a.From));
    }

    [Theory]
    [InlineData(404, SpeechErrors.Refused, 1)]
    [InlineData(503, SpeechErrors.Network, 4)]
    public async Task AServerThatSaysNo_IsReported(int status, string error, int tries)
    {
        var service = await Started();
        _serve = (ctx, _, _) =>
        {
            ctx.Response.StatusCode = status;
            return Task.CompletedTask;
        };

        service.Start("one");
        await Settled(service);

        Assert.Equal((SpeechStates.Error, error), (service.Status.State, service.Status.Error));
        Assert.Equal(tries, _asked.Count);
        Assert.Null(service.ModelPath);
    }

    [Fact]
    public async Task AFileThatIsNotTheModel_IsThrownAway()
    {
        var service = await Started();
        _serve = (ctx, bytes, from) => Send(ctx, new byte[bytes.Length], from, bytes.Length);

        service.Start("one");
        await Settled(service);

        Assert.Equal(SpeechErrors.Checksum, service.Status.Error);
        Assert.Empty(Files);
        Assert.Empty(_probe.Asked);
    }

    [Fact]
    public async Task AModelTheEngineCannotLoad_IsNotSwitchedOn()
    {
        var service = await Started();
        _probe.Works = false;

        service.Start("one");
        await Settled(service);

        Assert.Equal(SpeechErrors.LoadFailed, service.Status.Error);
        Assert.Null(service.ModelPath);
        Assert.Empty(Files);
    }

    [Fact]
    public async Task WithTooLittleRoom_NothingIsFetched()
    {
        var service = await Started();
        service.FreeBytes = _ => 50_000_000;

        service.Start("one");
        await Settled(service);

        Assert.Equal(SpeechErrors.DiskSpace, service.Status.Error);
        Assert.Empty(_asked);
    }

    [Fact]
    public async Task OneAtATime_AndCancelLeavesNothingBehind()
    {
        var service = await Started();
        _serve = Stall;

        service.Start("one");
        await Until(() => service.Status.Done > 0, "some progress");
        Assert.Equal((long)First.Length, service.Status.Total);
        Assert.Equal(SpeechStart.Busy, service.Start("two"));

        Assert.True(await service.CancelAsync());
        Assert.Equal(SpeechStates.Off, service.Status.State);
        Assert.Empty(Files);
        Assert.False(await service.CancelAsync());
    }

    [Fact]
    public async Task ARestart_CarriesOnTheSameDownload_ThenFindsItReady()
    {
        var before = await Started();
        _serve = Stall;
        before.Start("one");
        await Until(() => before.Status.Done >= First.Length / 2, "half of it");
        await before.StopAsync(default);
        Assert.Equal(["ggml-one.bin.part"], Files);

        _serve = null;
        var after = await Started();
        await Until(() => after.Status.State == SpeechStates.Ready, "the resumed download");
        Assert.Equal((long)First.Length / 2, _asked.Last().From);

        var third = New();
        var atStart = new List<bool>();
        third.Ready += atStart.Add;
        Assert.Equal(SpeechStates.Checking, third.Status.State);
        Assert.Equal(SpeechStart.Busy, third.Start("two"));
        await third.StartAsync(default);
        await Until(() => third.Status.State == SpeechStates.Ready, "the start-up check");
        Assert.Equal([true], atStart);
    }

    [Fact]
    public async Task ChangingModel_KeepsTheOldOneUntilTheNewOneWorks_ThenRemoves()
    {
        var service = await Started();
        var changes = 0;
        service.Changed += () => changes++;
        service.Start("one");
        await Settled(service);
        var old = service.ModelPath;

        _serve = Stall;
        service.Start("two");
        await Until(() => service.Status.Done > 0, "some progress");
        Assert.Equal(old, service.ModelPath);
        Assert.Equal(("two", "one"), (service.Status.Model, service.Status.Active));
        await service.CancelAsync();
        Assert.Equal((SpeechStates.Ready, old), (service.Status.State, service.ModelPath));

        _serve = null;
        service.Start("two");
        await Settled(service);
        Assert.Equal(["ggml-two.bin"], Files);
        Assert.Equal(2, changes);

        Assert.True(await service.RemoveAsync());
        Assert.Equal(SpeechStates.Off, service.Status.State);
        Assert.Null(service.ModelPath);
        Assert.Empty(Files);
    }

    [Fact]
    public async Task AModelSetInTheConfiguration_Wins()
    {
        Directory.CreateDirectory(_dir);
        var own = Path.Combine(_dir, "mine.bin");
        await File.WriteAllBytesAsync(own, [1, 2, 3]);
        var service = await Started(own);

        Assert.Equal(own, service.ModelPath);
        Assert.True(service.Status.ManagedByConfig);
        Assert.Equal(SpeechStart.Managed, service.Start("one"));
        Assert.False(await service.RemoveAsync());
        Assert.True(File.Exists(own));

        var missing = await Started(own + ".gone");
        Assert.Equal((SpeechStates.Error, SpeechErrors.MissingFile), (missing.Status.State, missing.Status.Error));
        Assert.Equal(SpeechStart.Unknown, (await Started()).Start("enormous"));
    }

    private async Task WithApp(Func<App, Task> test) => await WithAppAsync(test, services: s =>
    {
        s.RemoveAll<OutboundPolicy>();
        s.AddSingleton(sp => new OutboundPolicy(sp.GetRequiredService<InstanceConfigStore>(), allowLoopback: true));
        s.RemoveAll<ISpeechProbe>();
        s.AddSingleton<ISpeechProbe>(_probe);
        s.RemoveAll<SpeechModelService>();
        s.AddSingleton(sp => new SpeechModelService(
            new ConfigurationBuilder().AddConfiguration(sp.GetRequiredService<IConfiguration>())
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Whisper:ModelUrl"] = _url + "/models" }).Build(),
            sp.GetRequiredService<IHostEnvironment>(), sp.GetRequiredService<OutboundPolicy>(), sp.GetRequiredService<ISpeechProbe>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<SpeechModelService>>()) { Catalog = Catalog });
    });

    private static async Task<JsonElement> Status(HttpClient client) =>
        await client.GetFromJsonAsync<JsonElement>("/api/transcription");

    private static Task<HttpResponseMessage> Download(HttpClient client, string model) =>
        client.PostAsJsonAsync("/api/transcription/download", new { model });

    private static async Task<string> Upload(HttpClient client, string name)
    {
        var wav = new byte[2048];
        "RIFF"u8.CopyTo(wav);
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        using var form = new MultipartFormDataContent { { new ByteArrayContent(wav), "file", name } };
        var res = await client.PostAsync("/api/media/upload", form);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return (await Json(res)).GetProperty("filename").GetString()!;
    }

    private static async Task<string?> TextState(HttpClient client, string file)
    {
        var meta = await client.GetFromJsonAsync<JsonElement>($"/api/media/{file}/meta");
        return meta.GetProperty("text").GetString();
    }

    [Fact]
    public Task OnlyAnAdministrator_InTheApp_ChoosesTheModel() => WithApp(async app =>
    {
        var member = app.Factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await app.Client.PostAsJsonAsync("/api/auth/users",
            new ProvisionRequest(Username: "bea", Name: "Bea", Email: "bea@b.c", Password: Pw, Role: "User"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await member.LoginAsync("bea", Pw)).StatusCode);
        await TestAuth.CompleteForcedPasswordChangeAsync(member, Pw);
        var key = KeyClient(app, await NewKeyAsync(app, "notes"));

        var seen = await Status(member);
        Assert.Equal(("off", false), (seen.GetProperty("state").GetString(), seen.GetProperty("canManage").GetBoolean()));
        Assert.True((await Status(app.Client)).GetProperty("canManage").GetBoolean());
        Assert.Equal(["one", "two"], seen.GetProperty("models").EnumerateArray().Select(m => m.GetProperty("id").GetString()));

        foreach (var client in new[] { member, key })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await Download(client, "one")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync("/api/transcription")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync("/api/transcription/download")).StatusCode);
        }
        Assert.Empty(_asked);
        Assert.Equal(HttpStatusCode.BadRequest, (await Download(app.Client, "enormous")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await app.Client.DeleteAsync("/api/transcription/download")).StatusCode);
    });

    [Fact]
    public Task InstallingAModel_SwitchesRecordingsOn_WithoutARestart() => WithApp(async app =>
    {
        async Task<(bool, bool)> Limits()
        {
            var res = await app.Client.GetAsync("/api/media/limits");
            return ((await Json(res)).GetProperty("transcription").GetBoolean(), res.Headers.CacheControl!.NoCache);
        }

        Assert.Equal((false, true), await Limits());
        app.Factory.Services.GetRequiredService<MediaJobQueue>().Backoff = _ => TimeSpan.FromMilliseconds(100);

        Assert.Equal(HttpStatusCode.Accepted, (await Download(app.Client, "one")).StatusCode);
        var speech = app.Factory.Services.GetRequiredService<SpeechModelService>();
        await Until(() => speech.Status.State == SpeechStates.Ready, "the model");
        Assert.Equal((true, true), await Limits());

        var open = await Upload(app.Client, "open.wav");
        var locked = await Upload(app.Client, "locked.wav");
        await app.Client.PutAsJsonAsync("/api/notes/secret",
            new NoteWrite("Secret", null, null, false, false, $"![[{locked}]]", Secure: true));
        await app.Client.PutAsJsonAsync("/api/notes/plain", new NoteWrite("Plain", null, null, false, false, $"![[{open}]]"));

        var jobs = app.Factory.Services.GetRequiredService<MediaJobQueue>();
        await Until(() => jobs.HasFailed(app.Uid, open, MediaTextStore.Transcript), "the stand-in model to be refused");
        Assert.Equal("failed", await TextState(app.Client, open));
        Assert.False(jobs.IsPending(app.Uid, locked, MediaTextStore.Transcript));
        Assert.False(jobs.HasFailed(app.Uid, locked, MediaTextStore.Transcript));

        Assert.Equal(HttpStatusCode.Accepted, (await app.Client.PostAsync($"/api/media/{open}/text/transcribe", null)).StatusCode);
        Assert.Contains(await TextState(app.Client, open), new[] { "pending", "failed" });
        await Until(() => jobs.HasFailed(app.Uid, open, MediaTextStore.Transcript), "the second go");

        Assert.Equal(HttpStatusCode.NoContent, (await app.Client.DeleteAsync("/api/transcription")).StatusCode);
        Assert.Equal((false, true), await Limits());
        Assert.Equal(HttpStatusCode.Conflict, (await app.Client.PostAsync($"/api/media/{open}/text/transcribe", null)).StatusCode);
    });

    [Fact]
    public void TheCatalog_IsWhatHuggingFacePublishes()
    {
        Assert.Equal(["base.en", "tiny.en", "tiny", "base"], SpeechModels.All.Select(m => m.Id));
        Assert.All(SpeechModels.All, m => Assert.Matches("^[0-9a-f]{64}$", m.Sha256));
        Assert.StartsWith("https://huggingface.co/", SpeechModels.DefaultBaseUrl);
    }
}
