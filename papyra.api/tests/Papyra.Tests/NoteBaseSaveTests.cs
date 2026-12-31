using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Papyra.Api.Storage;

namespace Papyra.Tests;

public sealed class NoteBaseSaveTests : IAsyncLifetime
{
    private const string Pw = "hunter2!";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "papyra-base-" + Guid.NewGuid().ToString("N"));
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    private sealed record State(string Title = "Trip", string Body = "one\n\ntwo\n\nthree", string[]? Tags = null,
        string? Color = null, bool Pinned = false, bool Archived = false, string Kind = "note");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Development");
            b.UseSetting("Papyra:DataDir", _dir);
        });
        _client = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await _client.PostSetupAsync(new SetupRequest(
            Username: "admin", Name: "Admin", Email: "a@b.c", Password: Pw))).StatusCode);
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        return Task.CompletedTask;
    }

    private static object Shape(State s) => new
    {
        title = s.Title, tags = s.Tags ?? [], color = s.Color, pinned = s.Pinned, archived = s.Archived, kind = s.Kind, body = s.Body,
    };

    private static object Payload(State s, State? b, bool? secure) => new
    {
        title = s.Title, tags = s.Tags ?? [], color = s.Color, pinned = s.Pinned, archived = s.Archived, kind = s.Kind, body = s.Body,
        secure, @base = b is null ? null : Shape(b),
    };

    private async Task<JsonElement> SaveAsync(State edit, State? from = null, string id = "n1", bool? secure = null, HttpClient? by = null)
    {
        var res = await (by ?? _client).PutAsJsonAsync($"/api/notes/{id}", Payload(edit, from, secure));
        Assert.True(res.StatusCode == HttpStatusCode.OK, $"{res.StatusCode}: {await res.Content.ReadAsStringAsync()}");
        return await res.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static string Outcome(JsonElement saved) => saved.GetProperty("outcome").GetString()!;
    private static string Body(JsonElement note) => note.GetProperty("body").GetString()!;
    private string SnapshotDir(string id = "n1") => Path.Combine(_dir, "users", "1", ".papyra", "snapshots", id);
    private string NoteFile(string id = "n1") => NoteFiles.Find(Path.Combine(_dir, "users", "1", "notes"), id);

    private async Task<List<string>> HistoryAsync(string id = "n1", string? unlock = null)
    {
        var found = new List<string>();
        foreach (var version in (await _client.GetFromJsonAsync<JsonElement>($"/api/notes/{id}/snapshots")).EnumerateArray())
        {
            var request = new HttpRequestMessage(HttpMethod.Get, $"/api/notes/{id}/snapshots/{version.GetProperty("id").GetString()}");
            if (unlock is not null) request.Headers.Add("X-Unlock-Token", unlock);
            var one = await (await _client.SendAsync(request)).Content.ReadFromJsonAsync<JsonElement>();
            found.Add($"{one.GetProperty("title").GetString()}|{Body(one)}");
        }
        return found;
    }

    [Fact]
    public async Task ASaveWithoutABaseAnswersAsBefore()
    {
        await SaveAsync(new State());
        var saved = await SaveAsync(new State(Body: "replaced"));
        Assert.False(saved.TryGetProperty("outcome", out _));
        Assert.Equal("replaced", Body(saved));
    }

    [Fact]
    public async Task EditsToDifferentPartsAreBothKept()
    {
        var start = new State();
        await SaveAsync(start);
        await SaveAsync(start with { Body = "ONE\n\ntwo\n\nthree" }, start);
        var saved = await SaveAsync(start with { Body = "one\n\ntwo\n\nTHREE" }, start);
        Assert.Equal("merged", Outcome(saved));
        Assert.Equal("ONE\n\ntwo\n\nTHREE", Body(saved));
        Assert.Contains("ONE\n\ntwo\n\nTHREE", await File.ReadAllTextAsync(NoteFile()));
    }

    [Fact]
    public async Task ASaveOnTopOfTheCurrentTextIsAPlainSave()
    {
        var start = new State();
        await SaveAsync(start);
        var saved = await SaveAsync(start with { Body = "one" }, start);
        Assert.Equal("saved", Outcome(saved));
        Assert.Equal("one", Body(saved));
    }

    [Fact]
    public async Task TheSamePartKeepsBothAndPutsBothVersionsInHistory()
    {
        var start = new State();
        await SaveAsync(start);
        await SaveAsync(start with { Body = "one\n\nphone\n\nthree" }, start);
        var saved = await SaveAsync(start with { Body = "one\n\nlaptop\n\nthree" }, start);
        Assert.Equal("kept_both", Outcome(saved));
        Assert.Equal("one\n\nphone\n\nlaptop\n\nthree", Body(saved));

        var history = await HistoryAsync();
        Assert.Contains("Trip|one\n\nphone\n\nthree", history);
        Assert.Contains("Trip|one\n\nlaptop\n\nthree", history);
        var labels = (await _client.GetFromJsonAsync<JsonElement>("/api/notes/n1/snapshots")).EnumerateArray()
            .Select(v => v.GetProperty("label").GetString()).ToList();
        Assert.Contains("before-merge", labels);
        Assert.Contains("offline", labels);
    }

    [Fact]
    public async Task UploadingTheSameEditTwiceChangesNothing()
    {
        var start = new State();
        await SaveAsync(start);
        await SaveAsync(start with { Body = "one\n\nphone\n\nthree" }, start);
        var edit = start with { Body = "one\n\nlaptop\n\nthree", Tags = ["b"] };
        var first = await SaveAsync(edit, start);
        var stamp = File.GetLastWriteTimeUtc(NoteFile());
        var again = await SaveAsync(edit, start);
        Assert.Equal("saved", Outcome(again));
        Assert.Equal(Body(first), Body(again));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(NoteFile()));
    }

    [Fact]
    public async Task DetailsMergeFieldByField()
    {
        var start = new State(Tags: ["a", "b"]);
        await SaveAsync(start);
        await SaveAsync(start with { Color = "sage", Tags = ["a", "b", "c"], Pinned = true }, start);
        var saved = await SaveAsync(start with { Title = "Trip 2", Tags = ["b", "d"], Archived = true }, start);
        Assert.Equal("merged", Outcome(saved));
        Assert.Equal("Trip 2", saved.GetProperty("title").GetString());
        Assert.Equal("sage", saved.GetProperty("color").GetString());
        Assert.True(saved.GetProperty("pinned").GetBoolean());
        Assert.True(saved.GetProperty("archived").GetBoolean());
        Assert.Equal(["b", "c", "d"], saved.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal(Body(saved), start.Body);
    }

    [Fact]
    public async Task ADetailsOnlyEditNeverPutsOldTextBack()
    {
        var start = new State();
        await SaveAsync(start);
        await SaveAsync(start with { Body = "newer" }, start);
        var saved = await SaveAsync(start with { Pinned = true }, start);
        Assert.Equal("newer", Body(saved));
        Assert.True(saved.GetProperty("pinned").GetBoolean());
    }

    [Fact]
    public async Task TwoNewTitlesTakeTheArrivingOneAndKeepTheOtherInHistory()
    {
        var start = new State();
        await SaveAsync(start);
        await SaveAsync(start with { Title = "From the phone" }, start);
        var saved = await SaveAsync(start with { Title = "From the laptop" }, start);
        Assert.Equal("From the laptop", saved.GetProperty("title").GetString());
        Assert.Contains($"From the phone|{start.Body}", await HistoryAsync());
    }

    [Fact]
    public async Task TagsMergedPastTheLimitAreStillKept()
    {
        var start = new State();
        await SaveAsync(start);
        await SaveAsync(start with { Tags = [.. Enumerable.Range(0, 15).Select(i => $"p{i}")] }, start);
        var saved = await SaveAsync(start with { Tags = [.. Enumerable.Range(0, 15).Select(i => $"l{i}")] }, start);
        Assert.Equal(30, saved.GetProperty("tags").GetArrayLength());
    }

    [Fact]
    public async Task ANoteDeletedForGoodComesBackWithTheEdit()
    {
        var start = new State();
        await SaveAsync(start);
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync("/api/notes/n1")).StatusCode);
        var saved = await SaveAsync(start with { Body = "written offline" }, start);
        Assert.Equal("restored", Outcome(saved));
        Assert.Equal("written offline", Body(saved));
    }

    [Fact]
    public async Task ANoteInTrashTakesTheEditAndStaysThere()
    {
        var start = new State();
        await SaveAsync(start);
        await _client.PostAsync("/api/notes/n1/trash", null);
        var saved = await SaveAsync(start with { Body = "written offline" }, start);
        Assert.Equal("written offline", Body(saved));
        Assert.True(saved.GetProperty("trashed").GetBoolean());
    }

    [Fact]
    public async Task AnEditFromBeforeTheNoteWasLockedIsMergedWithoutUnlockingOrShowingIt()
    {
        var token = await TestAuth.SetVaultPinAsync(_client, Pw);
        var start = new State();
        await SaveAsync(start);
        await SaveAsync(start with { Body = "one\n\nphone secret\n\nthree" }, secure: true);

        HttpRequestMessage Edit() => new(HttpMethod.Put, "/api/notes/n1")
        {
            Content = JsonContent.Create(Payload(start with { Body = "one\n\nlaptop\n\nthree" }, start, false)),
        };
        var res = await _client.SendAsync(Edit());
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Null(res.Headers.ETag);
        var raw = await res.Content.ReadAsStringAsync();
        Assert.DoesNotContain("phone secret", raw);
        var saved = JsonDocument.Parse(raw).RootElement;
        Assert.True(saved.GetProperty("secure").GetBoolean());
        Assert.Equal("kept_both", Outcome(saved));

        var withVaultOpen = Edit();
        withVaultOpen.Headers.Add("X-Unlock-Token", token);
        var again = await (await _client.SendAsync(withVaultOpen)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(again.GetProperty("secure").GetBoolean());

        var reveal = new HttpRequestMessage(HttpMethod.Get, "/api/notes/n1/secure");
        reveal.Headers.Add("X-Unlock-Token", token);
        Assert.Equal("one\n\nphone secret\n\nlaptop\n\nthree",
            Body(await (await _client.SendAsync(reveal)).Content.ReadFromJsonAsync<JsonElement>()));
        foreach (var file in Directory.GetFiles(SnapshotDir()).Append(NoteFile()))
        {
            var text = await File.ReadAllTextAsync(file);
            Assert.DoesNotContain("phone secret", text);
            Assert.DoesNotContain("laptop", text);
        }
        Assert.Contains("Trip|one\n\nphone secret\n\nthree", await HistoryAsync(unlock: token));
    }

    [Fact]
    public async Task ALockedNoteSavedFromAnotherDeviceKeepsTheVersionItReplaces()
    {
        var token = await TestAuth.SetVaultPinAsync(_client, Pw);
        var laptop = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await laptop.LoginAsync("admin", Pw)).StatusCode);
        await SaveAsync(new State(Body: "v1"), secure: true);
        await SaveAsync(new State(Body: "v2"));
        await SaveAsync(new State(Body: "v3 phone"));
        await SaveAsync(new State(Body: "v4 laptop"), by: laptop);
        var history = await HistoryAsync(unlock: token);
        Assert.Contains("Trip|v3 phone", history);
        Assert.DoesNotContain(Directory.GetFiles(SnapshotDir()).Select(File.ReadAllText), t => t.Contains("v3 phone"));
    }

    [Fact]
    public async Task AStaleIfMatchOnALockedNoteDoesNotRevealItsText()
    {
        var token = await TestAuth.SetVaultPinAsync(_client, Pw);
        await SaveAsync(new State(Body: "the secret"), secure: true);
        async Task<string> Stale(string? unlock)
        {
            var request = new HttpRequestMessage(HttpMethod.Put, "/api/notes/n1") { Content = JsonContent.Create(Payload(new State(Body: "x"), null, null)) };
            request.Headers.TryAddWithoutValidation("If-Match", "\"nope\"");
            if (unlock is not null) request.Headers.Add("X-Unlock-Token", unlock);
            var res = await _client.SendAsync(request);
            Assert.Equal(HttpStatusCode.PreconditionFailed, res.StatusCode);
            return await res.Content.ReadAsStringAsync();
        }
        Assert.DoesNotContain("the secret", await Stale(null));
        Assert.Contains("the secret", await Stale(token));
    }

    [Fact]
    public async Task ASaveThatKeepsALockedTextDoesNotRevealIt()
    {
        await TestAuth.SetVaultPinAsync(_client, Pw);
        await SaveAsync(new State(Body: "the secret"), secure: true);
        var pinned = await SaveAsync(new State(Body: "", Pinned: true));
        Assert.True(pinned.GetProperty("pinned").GetBoolean());
        Assert.Equal(string.Empty, Body(pinned));
        Assert.Equal("typed", Body(await SaveAsync(new State(Body: "typed"))));
    }

    [Fact]
    public async Task RetitlingAndTypingAtOnceLeavesOneFile()
    {
        var start = new State();
        await SaveAsync(start);
        await Task.WhenAll(Enumerable.Range(0, 12).Select(i =>
            SaveAsync(start with { Title = $"Trip {i}", Body = $"{start.Body}\n\nline {i}" }, start)));
        Assert.Single(Directory.GetFiles(Path.Combine(_dir, "users", "1", "notes"), "*.md", SearchOption.AllDirectories));
        var text = await File.ReadAllTextAsync(NoteFile());
        Assert.All(Enumerable.Range(0, 12), i => Assert.Contains($"line {i}", text));
    }

    [Fact]
    public async Task ABaseWithoutItsTextIsRefused()
    {
        await SaveAsync(new State());
        var res = await _client.PutAsJsonAsync("/api/notes/n1", new { title = "Trip", body = "x", pinned = false, archived = false, @base = new { title = "Trip" } });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal("base_invalid", (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task ManyDevicesSavingAtOnceLoseNothing()
    {
        var start = new State(Body: string.Join("\n", Enumerable.Range(0, 20).Select(i => $"- [ ] item {i}")), Kind: "todo");
        await SaveAsync(start);
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i =>
            SaveAsync(start with { Body = start.Body.Replace($"- [ ] item {i}\n", $"- [x] item {i}\n") + (i == 19 ? "\n- [ ] extra" : "") }, start)));
        var note = await _client.GetFromJsonAsync<JsonElement>("/api/notes/n1");
        var expected = string.Join("\n", Enumerable.Range(0, 20).Select(i => i == 19 ? "- [ ] item 19" : $"- [x] item {i}")) + "\n- [ ] extra";
        Assert.Equal(expected, Body(note).TrimEnd('\n'));
    }

    [Fact]
    public async Task VersionsFromAMergeOutliveOrdinaryOnes()
    {
        var snapshots = _factory.Services.GetRequiredService<SnapshotService>();
        await SaveAsync(new State());
        var dir = SnapshotDir();
        Directory.CreateDirectory(dir);
        string Aged(int days, bool labelled)
        {
            var ticks = DateTime.UtcNow.AddDays(-days).Ticks;
            var path = Path.Combine(dir, $"{ticks}.md");
            File.WriteAllText(path, $"---\nid: n1\ntitle: Trip\n---\n\naged {days} {labelled}\n");
            if (labelled) File.WriteAllText(Path.ChangeExtension(path, ".label"), "{\"kind\":\"offline\",\"uid\":1}");
            return path;
        }
        var plain = Aged(8, false);
        var merged = Aged(9, true);
        var ancient = Aged(31, true);
        await snapshots.CaptureAsync(dir, NoteFile(), force: true);
        Assert.False(File.Exists(plain));
        Assert.True(File.Exists(merged));
        Assert.False(File.Exists(ancient));
        Assert.False(File.Exists(Path.ChangeExtension(ancient, ".label")));
    }
}
