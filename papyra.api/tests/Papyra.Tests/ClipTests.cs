using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Papyra.Api.Collab;
using Papyra.Api.Data;
using Papyra.Api.Hubs;
using Papyra.Api.Models;
using Papyra.Api.Storage;
using static Papyra.Tests.JournalEndpointsTests;

namespace Papyra.Tests;

public sealed class ClipTests
{
    private const string Page = "https://news.example.com/2026/story";

    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private sealed class FakeFetcher : IClipFetcher
    {
        public string? Html { get; set; }
        public Dictionary<string, byte[]> Files { get; } = new();
        public List<string> Asked { get; } = [];

        public Task<string?> PageAsync(string url, CancellationToken ct)
        {
            Asked.Add(url);
            return Task.FromResult(Html);
        }

        public Task<byte[]?> FileAsync(string url, int maxBytes, CancellationToken ct)
        {
            Asked.Add(url);
            return Task.FromResult(Files.TryGetValue(url, out var bytes) && bytes.Length <= maxBytes ? bytes : null);
        }
    }

    private static CaptureSink Sink(App app, IClipFetcher fetcher)
    {
        var sp = app.Factory.Services;
        return new CaptureSink(
            sp.GetRequiredService<VaultState>(), sp.GetRequiredService<MarkdownStorageService>(), sp.GetRequiredService<WriteRing>(),
            sp.GetRequiredService<SearchIndexService>(), sp.GetRequiredService<SnapshotService>(), sp.GetRequiredService<NoteBodyWriter>(),
            sp.GetRequiredService<NoteWriteLocks>(), sp.GetRequiredService<VaultObserverOptions>(), sp.GetRequiredService<IConfiguration>(),
            sp.GetRequiredService<IHostEnvironment>(), sp.GetRequiredService<IHubContext<NotesHub>>(), sp.GetRequiredService<MediaJobQueue>(),
            sp.GetRequiredService<MediaMetaStore>(), sp.GetRequiredService<EmbeddingService>(), sp.GetRequiredService<WebhookDispatcherService>(),
            sp.GetRequiredService<ClipLedger>(), fetcher, sp.GetRequiredService<JournalService>(), sp.GetRequiredService<JournalSettings>(),
            sp.GetRequiredService<ILoggerFactory>());
    }

    private static ClipRequest Request(string url = Page, string? title = "A story", string? markdown = null, string? selection = null,
        bool images = false, bool fetch = false, string? note = null) =>
        new(url, title, markdown, selection, null, null, note, images, fetch);

    private static async Task<JsonElement> Clip(HttpClient c, object body)
    {
        var res = await c.PostAsJsonAsync("/api/clip", body);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await Json(res);
    }

    private static async Task<Note> NoteOf(App app, string id) =>
        (await app.Client.GetFromJsonAsync<List<Note>>("/api/notes"))!.Single(n => n.Id == id);

    private static string Id(JsonElement clip) => clip.GetProperty("id").GetString()!;
    private static bool Created(JsonElement clip) => clip.GetProperty("created").GetBoolean();

    [Theory]
    [InlineData("https://Example.COM:443/a?utm_source=x&id=3&fbclid=abc#top", "https://example.com/a?id=3")]
    [InlineData("http://user:secret@example.com/path", "http://example.com/path")]
    [InlineData("https://example.com/app#/page/2", "https://example.com/app#/page/2")]
    [InlineData("  https://example.com  ", "https://example.com/")]
    public void AUrl_IsKeptWithoutTrackingOrCredentials(string raw, string expected)
    {
        Assert.True(ClipText.TryNormalizeUrl(raw, out var url));
        Assert.Equal(expected, url);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/relative/path")]
    [InlineData("ftp://example.com/x")]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///etc/passwd")]
    public void OnlyWebAddresses_AreAccepted(string? raw) => Assert.False(ClipText.TryNormalizeUrl(raw, out _));

    [Fact]
    public void PageText_CannotReachIntoTheVault_ButCodeIsLeftAsItWas()
    {
        var md = string.Join('\n',
            "See [[My secret plan]] and ![[passport.jpg]].",
            "A [link](/about) and ![pic](img/a.png) and [mine](/api/media/photo.png).",
            "[bad](javascript:alert(1)) <script>alert(1)</script> <a href=\"/x\">x</a>",
            "Run `[[ -f x ]]` first.",
            "```bash", "if [[ -n \"$1\" ]]; then echo [x](/y); fi", "```");
        var clean = ClipText.Clean(md, Page);

        Assert.Contains("\\[\\[My secret plan]]", clean);
        Assert.Contains("!\\[\\[passport.jpg]]", clean);
        Assert.Contains("[link](https://news.example.com/about)", clean);
        Assert.Contains("![pic](https://news.example.com/2026/img/a.png)", clean);
        Assert.Contains("[mine](https://news.example.com/api/media/photo.png)", clean);
        Assert.Contains("[bad](#", clean);
        Assert.DoesNotContain("<script>", clean);
        Assert.Contains("href=\"https://news.example.com/x\"", clean);
        Assert.Contains("`[[ -f x ]]`", clean);
        Assert.Contains("if [[ -n \"$1\" ]]; then echo [x](/y); fi", clean);
        Assert.Empty(MediaRefParser.Extract(ClipText.Clean("![[passport.jpg]]", Page)));
    }

    [Fact]
    public void SavedImages_ReplaceTheirLinks_IncludingLinkedOnes()
    {
        var md = "[![big](https://img.example/a.png)](https://example.com/full) then ![b](https://img.example/b.png) and `![c](https://img.example/a.png)`";
        Assert.Equal(["https://img.example/a.png", "https://img.example/b.png"], ClipText.ImageUrls(md));
        var swapped = ClipText.EmbedImages(md, new Dictionary<string, string> { ["https://img.example/a.png"] = "a-1.png" });
        Assert.Equal("![[a-1.png]] then ![b](https://img.example/b.png) and `![c](https://img.example/a.png)`", swapped);
    }

    [Fact]
    public Task AnArticle_BecomesANoteInTheInbox_WithItsSourceInTheFile() => WithAppAsync(async app =>
    {
        var clip = await Clip(app.Client, new { url = Page + "?utm_medium=mail", title = "A  story\n", markdown = "## Head\n\nWords.", tags = new[] { "reading", "inbox" }, note = "for later" });
        Assert.True(Created(clip));

        var note = await NoteOf(app, Id(clip));
        Assert.Equal("A story", note.Title);
        Assert.Equal(["Inbox", "reading"], note.Tags);
        Assert.Equal("note", note.Kind);
        Assert.Equal($"for later\n\nSource: [news.example.com]({Page})\n\n## Head\n\nWords.\n", note.Body.Replace("\r\n", "\n"));

        var file = Directory.GetFiles(app.Notes, "*.md").Single();
        var disk = await File.ReadAllTextAsync(file);
        Assert.Contains($"source: {Page}", disk);
        Assert.Matches(@"clipped: .?\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ", disk);
        Assert.False(Directory.Exists(Path.Combine(app.Notes, "journal")));
    });

    [Fact]
    public Task SourceAndClipped_SurviveALaterEdit() => WithAppAsync(async app =>
    {
        var id = Id(await Clip(app.Client, new { url = Page, title = "A story", markdown = "Words." }));
        await app.Client.PutAsJsonAsync($"/api/notes/{id}", new NoteWrite("Renamed", ["Inbox"], null, false, false, "Edited."));
        var disk = await File.ReadAllTextAsync(Directory.GetFiles(app.Notes, "*.md").Single());
        Assert.Contains($"source: {Page}", disk);
        Assert.Contains("clipped:", disk);
    });

    [Fact]
    public Task TheSamePageTheSameWay_IsSavedOnce() => WithAppAsync(async app =>
    {
        var article = await Clip(app.Client, new { url = Page, markdown = "Words." });
        var again = await Clip(app.Client, new { url = Page + "?utm_source=y#section", markdown = "Words, changed." });
        Assert.False(Created(again));
        Assert.Equal(Id(article), Id(again));

        var bookmark = await Clip(app.Client, new { url = Page });
        var quote = await Clip(app.Client, new { url = Page, selection = "one line" });
        var other = await Clip(app.Client, new { url = Page, selection = "another line" });
        Assert.Equal(4, new[] { Id(article), Id(bookmark), Id(quote), Id(other) }.Distinct().Count());
        Assert.False(Created(await Clip(app.Client, new { url = Page, selection = "one line" })));

        await app.Client.PostAsync($"/api/notes/{Id(article)}/trash", null);
        var afresh = await Clip(app.Client, new { url = Page, markdown = "Words." });
        Assert.True(Created(afresh));
        Assert.NotEqual(Id(article), Id(afresh));
    });

    [Fact]
    public Task TwoClipsAtOnce_MakeOneNote() => WithAppAsync(async app =>
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Clip(app.Client, new { url = Page, markdown = "Words." })));
        Assert.Single(results.Select(Id).Distinct());
        Assert.Single(results, Created);
    });

    [Fact]
    public Task ASelectionIsAQuote_ABookmarkIsJustTheLink_AndACollectionIsATag() => WithAppAsync(async app =>
    {
        var quote = await NoteOf(app, Id(await Clip(app.Client, new { url = Page, selection = "First.\n\nSecond [[x]].", collection = "Recipes" })));
        Assert.Equal(["Recipes"], quote.Tags);
        Assert.Contains("> First.\n>\n> Second \\[\\[x]].", quote.Body.Replace("\r\n", "\n"));

        var mark = await NoteOf(app, Id(await Clip(app.Client, new { url = "https://example.com/(a)" })));
        Assert.Equal("example.com/(a)", mark.Title);
        Assert.Equal("Source: [example.com](https://example.com/%28a%29)\n", mark.Body.Replace("\r\n", "\n"));
    });

    [Fact]
    public Task BadInput_IsRefused_AndWritesNothing() => WithAppAsync(async app =>
    {
        var bad = await app.Client.PostAsJsonAsync("/api/clip", new { url = "javascript:alert(1)" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, bad.StatusCode);
        var huge = await app.Client.PostAsJsonAsync("/api/clip", new { url = Page, markdown = new string('a', CaptureSink.MaxMarkdown + 1) });
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, huge.StatusCode);
        var tag = await app.Client.PostAsJsonAsync("/api/clip", new { url = Page, tags = new[] { new string('t', 41) } });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, tag.StatusCode);
        Assert.False(Directory.Exists(app.Notes) && Directory.GetFiles(app.Notes, "*.md").Length > 0);
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.Factory.CreateClient().PostAsJsonAsync("/api/clip", new { url = Page })).StatusCode);
    });

    [Fact]
    public Task ARunawayClipper_IsSlowedDown() => WithAppAsync(async app =>
    {
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 62; i++) codes.Add((await app.Client.PostAsJsonAsync("/api/clip", new { url = "not a url" })).StatusCode);
        Assert.Equal(60, codes.Count(c => c == HttpStatusCode.UnprocessableEntity));
        Assert.Equal(HttpStatusCode.TooManyRequests, codes[^1]);
        Assert.Equal(HttpStatusCode.OK, (await app.Client.GetAsync("/api/clip")).StatusCode);
    });

    [Fact]
    public Task PrivateAddresses_AreNeverFetched() => WithAppAsync(async app =>
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var local = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        try
        {
            var images = await Clip(app.Client, new
            {
                url = Page, saveImages = true,
                markdown = $"![a]({local}/a.png) ![b](http://169.254.169.254/latest/meta-data) ![c](http://localhost/c.png)",
            });
            Assert.Equal(0, images.GetProperty("images").GetInt32());
            Assert.Contains($"{local}/a.png", (await NoteOf(app, Id(images))).Body);

            var read = await Clip(app.Client, new { url = local + "/page", fetch = true });
            Assert.True(Created(read));
            Assert.StartsWith("Source: [127.0.0.1]", (await NoteOf(app, Id(read))).Body);
            Assert.False(listener.Pending());
        }
        finally { listener.Stop(); }
    });

    [Fact]
    public Task SavingImages_CopiesRealPicturesIntoMedia_AndLeavesTheRestLinked() => WithAppAsync(async app =>
    {
        var fetcher = new FakeFetcher();
        fetcher.Files["https://img.example/photo.png"] = Png;
        fetcher.Files["https://img.example/not.png"] = Encoding.UTF8.GetBytes("<html>no</html>");
        fetcher.Files["https://img.example/vector.svg"] = Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"><script/></svg>");
        var md = "![p](https://img.example/photo.png)\n![n](https://img.example/not.png)\n![v](https://img.example/vector.svg)\n![g](https://img.example/gone.png)";

        var result = await Sink(app, fetcher).ClipAsync(app.Uid, Request(markdown: md, images: true), CaptureActor.Owner, default);

        Assert.Equal(1, result.Images);
        var body = (await NoteOf(app, result.Id!)).Body;
        var name = Assert.Single(MediaRefParser.Extract(body));
        Assert.StartsWith("photo-", name);
        Assert.True(File.Exists(Path.Combine(app.Dir, "users", app.Uid, "media", name)));
        Assert.Contains("https://img.example/not.png", body);
        Assert.Contains("https://img.example/vector.svg", body);
        Assert.Contains("https://img.example/gone.png", body);
        var served = await app.Client.GetAsync($"/api/media/{name}");
        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
    });

    [Fact]
    public Task SavingAgain_MakesANewNote_OnlyWhenAsked() => WithAppAsync(async app =>
    {
        var first = await Clip(app.Client, new { url = Page, markdown = "Old words." });
        var same = await Clip(app.Client, new { url = Page, markdown = "New words." });
        Assert.False(Created(same));
        Assert.Equal(Id(first), Id(same));

        var copy = await Clip(app.Client, new { url = Page, markdown = "New words.", again = true });
        Assert.True(Created(copy));
        Assert.NotEqual(Id(first), Id(copy));
        Assert.Contains("New words.", (await NoteOf(app, Id(copy))).Body);
        Assert.Equal(Id(copy), Id(await Clip(app.Client, new { url = Page, markdown = "Third." })));
    });

    [Fact]
    public Task Fetch_ReadsThePageOnTheServer_OrFallsBackToABookmark() => WithAppAsync(async app =>
    {
        var paragraph = "This is a long and readable paragraph about gardens, soil and the patient work of growing things. ";
        var fetcher = new FakeFetcher
        {
            Html = $"<html><head><title>Gardens</title></head><body><article><h1>Gardens</h1>{string.Concat(Enumerable.Repeat($"<p>{paragraph}{paragraph}</p>", 6))}<p>See [[Plan]].</p></article></body></html>",
        };
        var sink = Sink(app, fetcher);

        var read = await sink.ClipAsync(app.Uid, Request(title: null, fetch: true), CaptureActor.Owner, default);
        var note = await NoteOf(app, read.Id!);
        Assert.Equal("Gardens", note.Title);
        Assert.Contains("patient work of growing things", note.Body);
        Assert.DoesNotContain("[[Plan]]", note.Body);

        var again = await sink.ClipAsync(app.Uid, Request(title: null, fetch: true), CaptureActor.Owner, default);
        Assert.Equal(ClipStatus.Existing, again.Status);
        Assert.Single(fetcher.Asked);

        fetcher.Html = null;
        var bare = await sink.ClipAsync(app.Uid, Request("https://example.com/gone", null, fetch: true), CaptureActor.Owner, default);
        Assert.Equal(ClipStatus.Saved, bare.Status);
        var later = await sink.ClipAsync(app.Uid, Request("https://example.com/gone", markdown: "Now readable."), CaptureActor.Owner, default);
        Assert.Equal(ClipStatus.Saved, later.Status);
        Assert.NotEqual(bare.Id, later.Id);
    });

    [Fact]
    public Task AClipsOwnLinks_AreNeverArchived_ButOnesAddedLaterAre() => WithAppAsync(async app =>
    {
        var id = Id(await Clip(app.Client, new { url = Page, markdown = "[a](https://example.com/a) and [b](https://example.com/b)" }));
        var body = (await NoteOf(app, id)).Body;
        var archiver = app.Factory.Services.GetRequiredService<WebArchiverService>();
        var asked = new List<string>();
        archiver.Fetcher = (url, _) => { asked.Add(url); return Task.FromResult<string?>(null); };

        await archiver.ProcessJobAsync(new WebArchiverService.Job(app.Uid, id, body), default);
        Assert.Empty(asked);

        await archiver.ProcessJobAsync(new WebArchiverService.Job(app.Uid, id, body + "\nhttps://example.com/mine"), default);
        Assert.Equal(["https://example.com/mine"], asked);
    });

    [Fact]
    public Task AClipByKey_IsCreditedInHistory() => WithAppAsync(async app =>
    {
        var key = KeyClient(app, await NewKeyAsync(app, "capture"));
        var id = Id(await Clip(key, new { url = Page, title = "A story", markdown = "Words." }));
        await app.Client.PutAsJsonAsync($"/api/notes/{id}", new NoteWrite("A story", ["Inbox"], null, false, false, "Mine now."));

        var versions = await app.Client.GetFromJsonAsync<JsonElement>($"/api/notes/{id}/snapshots");
        var editors = versions.EnumerateArray().SelectMany(v => v.GetProperty("editors").EnumerateArray()).Select(e => e.ToString()).ToList();
        Assert.Contains(editors, e => e.Contains("script"));
    });

    [Fact]
    public Task ACaptureKey_ReachesTheClipperAndNothingElse() => WithAppAsync(async app =>
    {
        var token = await NewKeyAsync(app, "capture");
        Assert.StartsWith("papyra_c_", token);
        var key = KeyClient(app, token);
        var clipped = Id(await Clip(key, new { url = Page }));
        Assert.Equal(HttpStatusCode.OK, (await key.GetAsync("/api/clip")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await key.GetAsync("/health")).StatusCode);

        foreach (var (method, path) in new[]
        {
            ("GET", "/api/notes"), ("GET", $"/api/notes/{clipped}"), ("PUT", $"/api/notes/{clipped}"), ("DELETE", $"/api/notes/{clipped}"),
            ("POST", $"/api/notes/{clipped}/trash"), ("GET", $"/api/notes/{clipped}/snapshots"), ("GET", "/api/search?q=story"),
            ("GET", "/api/journal/today"), ("PUT", "/api/journal/2026-01-01"), ("GET", "/api/todos/due"), ("GET", "/api/keys"),
            ("POST", "/api/keys"), ("GET", "/api/auth/me"), ("GET", "/api/media/x.png"), ("POST", "/api/media/upload"),
            ("GET", "/api/categories"), ("GET", "/api/export/notes"), ("GET", "/api/inbox"), ("POST", "/hubs/notes/negotiate"),
            ("GET", "/api/clipboard"),
        })
        {
            var res = await key.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));
            Assert.True(res.StatusCode == HttpStatusCode.Forbidden, $"{method} {path} answered {(int)res.StatusCode}");
            Assert.Equal("key_scope", (await Json(res)).GetProperty("code").GetString());
        }

        var bearer = app.Factory.CreateClient();
        bearer.DefaultRequestHeaders.Authorization = new("Bearer", token);
        Assert.Equal(HttpStatusCode.OK, (await bearer.GetAsync("/api/clip")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await bearer.GetAsync("/api/notes")).StatusCode);

    });

    [Fact]
    public Task OtherKeys_ANotesKeyMayClip_AJournalKeyMayNot() => WithAppAsync(async app =>
    {
        var journal = KeyClient(app, await NewKeyAsync(app, "journal"));
        Assert.Equal(HttpStatusCode.Forbidden, (await journal.PostAsJsonAsync("/api/clip", new { url = Page })).StatusCode);
        var notes = KeyClient(app, await NewKeyAsync(app, "notes"));
        Assert.Equal(HttpStatusCode.OK, (await notes.PostAsJsonAsync("/api/clip", new { url = Page })).StatusCode);
    });

    [Fact]
    public Task ACaptureKey_IsUnknownToAServerThatHashesTheBareToken() => WithAppAsync(async app =>
    {
        var token = await NewKeyAsync(app, "capture");
        var bare = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        using var scope = app.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.ApiKeys.AnyAsync(k => k.TokenHash == bare));
        Assert.Equal("capture", (await db.ApiKeys.SingleAsync()).Scope);
    });

    private static string Verifier() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    private static async Task<JsonElement> Claim(HttpClient c, string verifier)
    {
        var res = await c.PostAsJsonAsync("/api/clip/pair", new { verifier });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await Json(res);
    }

    [Fact]
    public Task Pairing_HandsTheKeyOnce_AndOnlyToWhoeverHoldsTheSecret() => WithAppAsync(async app =>
    {
        var extension = app.Factory.CreateClient();
        var verifier = Verifier();
        var challenge = ClipPairingStore.ChallengeOf(verifier);
        Assert.Equal("pending", (await Claim(extension, verifier)).GetProperty("status").GetString());

        var approved = await app.Client.PostAsJsonAsync("/api/keys/pair", new { challenge, name = "Clipper (Chrome)", code = await TestAuth.CodeAsync(app.Client) });
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        Assert.DoesNotContain("papyra_c_", await approved.Content.ReadAsStringAsync());

        Assert.Equal("pending", (await Claim(extension, challenge)).GetProperty("status").GetString());
        Assert.Equal("pending", (await Claim(extension, Verifier())).GetProperty("status").GetString());

        var claimed = await Claim(extension, verifier);
        Assert.Equal("ok", claimed.GetProperty("status").GetString());
        var token = claimed.GetProperty("token").GetString()!;
        Assert.StartsWith("papyra_c_", token);
        Assert.Equal("pending", (await Claim(extension, verifier)).GetProperty("status").GetString());

        var key = KeyClient(app, token);
        Assert.Equal(HttpStatusCode.OK, (await key.GetAsync("/api/clip")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await key.GetAsync("/api/notes")).StatusCode);
        var listed = await app.Client.GetFromJsonAsync<JsonElement>("/api/keys");
        Assert.Equal("capture", listed[0].GetProperty("scope").GetString());
        Assert.Equal("Clipper (Chrome)", listed[0].GetProperty("name").GetString());
    });

    [Fact]
    public Task Pairing_NeedsASignedInPersonAndTheirCode() => WithAppAsync(async app =>
    {
        var challenge = ClipPairingStore.ChallengeOf(Verifier());
        object Body(string? code, string? c = null) => new { challenge = c ?? challenge, code };

        Assert.Equal(HttpStatusCode.Unauthorized, (await app.Factory.CreateClient().PostAsJsonAsync("/api/keys/pair", Body("000000"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.Client.PostAsJsonAsync("/api/keys/pair", Body("000000"))).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await app.Client.PostAsJsonAsync("/api/keys/pair", Body("000000", "not-a-hash"))).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await app.Factory.CreateClient().PostAsJsonAsync("/api/clip/pair", new { verifier = "short" })).StatusCode);

        var notes = KeyClient(app, await NewKeyAsync(app, "notes"));
        var refused = await notes.PostAsJsonAsync("/api/keys/pair", Body("000000"));
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("key_forbidden", (await Json(refused)).GetProperty("code").GetString());
        var listed = await app.Client.GetFromJsonAsync<JsonElement>("/api/keys");
        Assert.Equal(1, listed.GetArrayLength());
    });

    [Fact]
    public void AnApprovedPairing_ExpiresIfNobodyCollectsIt()
    {
        var clock = new ManualClock();
        var store = new ClipPairingStore(clock);
        var verifier = Verifier();
        Assert.True(store.Put(ClipPairingStore.ChallengeOf(verifier), 1, "papyra_c_x"));
        Assert.False(store.Put(ClipPairingStore.ChallengeOf(verifier), 2, "papyra_c_y"));
        clock.Now += ClipPairingStore.Lifetime;
        Assert.Null(store.Take(verifier));
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 20, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public Task Appending_AddsToANote_AndRefusesWhatItMustNotTouch() => WithAppAsync(async app =>
    {
        Task<HttpResponseMessage> Put(string id, string body, string? kind = null, bool? secure = null) =>
            app.Client.PutAsJsonAsync($"/api/notes/{id}", new NoteWrite(id, null, null, false, false, body, Kind: kind, Secure: secure));
        await Put("plain", "Start.");
        await Put("list", "- [ ] one", kind: "todo");
        await Put("locked", "secret", secure: true);
        await Put("binned", "old");
        await app.Client.PostAsync("/api/notes/binned/trash", null);
        var sink = Sink(app, new FakeFetcher());
        var me = CaptureActor.Owner;

        Assert.Equal(AppendStatus.Ok, await sink.AppendAsync(app.Uid, "plain", "More.", me, default));
        Assert.Equal("Start.\n\nMore.\n", (await NoteOf(app, "plain")).Body.Replace("\r\n", "\n"));
        Assert.Equal(AppendStatus.Ok, await sink.AppendTodoAsync(app.Uid, "list", "two\nlines", me, default));
        Assert.Equal("- [ ] one\n- [ ] two lines\n", (await NoteOf(app, "list")).Body.Replace("\r\n", "\n"));

        Assert.Equal(AppendStatus.Refused, await sink.AppendTodoAsync(app.Uid, "plain", "x", me, default));
        Assert.Equal(AppendStatus.Locked, await sink.AppendAsync(app.Uid, "locked", "x", me, default));
        Assert.Equal(AppendStatus.NotFound, await sink.AppendAsync(app.Uid, "binned", "x", me, default));
        Assert.Equal(AppendStatus.NotFound, await sink.AppendAsync(app.Uid, "nothing", "x", me, default));
        Assert.DoesNotContain("x", (await NoteOf(app, "plain")).Body);
    });

    [Fact]
    public Task TwelveAppendsAtOnce_AllLand() => WithAppAsync(async app =>
    {
        await app.Client.PutAsJsonAsync("/api/notes/pile", new NoteWrite("Pile", null, null, false, false, "- [ ] zero", Kind: "todo"));
        var sink = Sink(app, new FakeFetcher());
        var all = await Task.WhenAll(Enumerable.Range(1, 12).Select(i => sink.AppendTodoAsync(app.Uid, "pile", "item " + i, CaptureActor.Owner, default)));
        Assert.All(all, s => Assert.Equal(AppendStatus.Ok, s));
        Assert.Equal(13, Checklist.Parse((await NoteOf(app, "pile")).Body).Count);
    });

    [Fact]
    public Task AppendingToTheJournal_WritesToday_AndALockedDayIsLeftAlone() => WithAppAsync(async app =>
    {
        var sink = Sink(app, new FakeFetcher());
        Assert.Equal(AppendStatus.Ok, await sink.AppendToJournalAsync(app.Uid, "From my phone.", new CaptureActor(-1, "Bot"), null, true, default));
        Assert.Contains("From my phone.", await File.ReadAllTextAsync(app.FileFor(app.Today)));

        var day = await Json(await app.Client.GetAsync($"/api/journal/{app.Today}"));
        Assert.Contains("From my phone.", day.GetProperty("body").GetString());
        Assert.Equal(HttpStatusCode.OK, (await PutDay(app.Client, app.Today, new { secure = true })).StatusCode);
        var before = await File.ReadAllTextAsync(app.FileFor(app.Today));
        Assert.Equal(AppendStatus.Locked, await sink.AppendToJournalAsync(app.Uid, "again", new CaptureActor(-1, "Bot"), null, true, default));
        Assert.Equal(before, await File.ReadAllTextAsync(app.FileFor(app.Today)));
    });
}
