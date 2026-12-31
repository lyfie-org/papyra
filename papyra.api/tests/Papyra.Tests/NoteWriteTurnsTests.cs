using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Papyra.Api.Collab;
using Papyra.Api.Storage;

namespace Papyra.Tests;

public sealed class NoteWriteTurnsTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "papyra-turns-" + Guid.NewGuid().ToString("N"));
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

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
            Username: "admin", Name: "Admin", Email: "a@b.c", Password: "hunter2!"))).StatusCode);
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        return Task.CompletedTask;
    }

    private T Get<T>() where T : notnull => _factory.Services.GetRequiredService<T>();

    private async Task SaveAsync(string id, string title, string body)
    {
        var res = await _client.PutAsJsonAsync($"/api/notes/{id}",
            new { title, tags = new[] { "home" }, pinned = false, archived = false, body });
        Assert.True(res.IsSuccessStatusCode, $"{res.StatusCode}");
    }

    private async Task<List<string>> FilesOfAsync(string id)
    {
        var found = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(_dir, "users", "1", "notes"), "*.md", SearchOption.AllDirectories))
            if ((await File.ReadAllTextAsync(file)).Contains($"id: {id}\n")) found.Add(file);
        return found;
    }

    private async Task WhileRenamedAsync(string id, Func<Task> act)
    {
        var state = Get<VaultState>();
        var ring = Get<WriteRing>();
        Task running;
        using (await Get<NoteWriteLocks>().AcquireAsync("1", id, default))
        {
            running = act();
            await Task.WhenAny(running, Task.Delay(700));
            var path = state.PathFor("1", id);
            if (path is not null && File.Exists(path))
            {
                var note = (await Get<MarkdownStorageService>().ReadAsync(path))!;
                note.Title = "Renamed";
                note.Body = "typed meanwhile";
                var moved = NoteFileNamer.Move("1", path, NoteFileNamer.TargetPath(path, "renamed", id), state, ring, NullLogger.Instance);
                ring.Mark(moved);
                await Get<MarkdownStorageService>().WriteAsync(moved, note);
                state.Upsert("1", moved, note);
            }
        }
        await running.WaitAsync(TimeSpan.FromSeconds(20));
    }

    private Task Post(string url, object? body = null) => _client.PostAsJsonAsync(url, body ?? new { });

    [Theory]
    [InlineData("trash")]
    [InlineData("untrash")]
    [InlineData("bulk trash")]
    [InlineData("bulk pin")]
    [InlineData("draft")]
    public async Task AChangeWaitsForASaveAndBuildsOnIt(string what)
    {
        await SaveAsync("n1", "First", "as it was ^abc123");
        await WhileRenamedAsync("n1", () => what switch
        {
            "trash" or "untrash" => Post($"/api/notes/n1/{what}"),
            "bulk trash" => Post("/api/notes/bulk", new { action = "trash", ids = new[] { "n1" } }),
            "bulk pin" => Post("/api/notes/bulk", new { action = "pin", ids = new[] { "n1" } }),
            _ => Post("/api/notes/n1/snapshots", new { title = "First", body = "a draft" }),
        });

        var file = Assert.Single(await FilesOfAsync("n1"));
        Assert.Contains("typed meanwhile", await File.ReadAllTextAsync(file));
    }

    [Theory]
    [InlineData("remove tag")]
    [InlineData("clean anchors")]
    public async Task ACleanUpNeverPutsBackTheTextFromBeforeASave(string what)
    {
        await SaveAsync("n1", "First", "as it was ^abc123");
        var path = Get<VaultState>().PathFor("1", "n1")!;
        var note = (await Get<MarkdownStorageService>().ReadAsync(path))!;
        note.Body = "typed meanwhile ^abc123";
        Task running;
        using (await Get<NoteWriteLocks>().AcquireAsync("1", "n1", default))
        {
            Get<WriteRing>().Mark(path);
            await Get<MarkdownStorageService>().WriteAsync(path, note);
            running = what == "remove tag" ? _client.DeleteAsync("/api/categories/home?fromNotes=true") : Get<BlockAnchorCleanup>().RunAsync(default);
            await Task.WhenAny(running, Task.Delay(700));
            Get<VaultState>().Upsert("1", path, note);
        }
        await running.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Contains("typed meanwhile", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task ADeleteRemovesTheNoteUnderItsNewName()
    {
        await SaveAsync("n1", "First", "as it was");
        await WhileRenamedAsync("n1", () => _client.DeleteAsync("/api/notes/n1"));
        Assert.Empty(await FilesOfAsync("n1"));
    }

    [Fact]
    public async Task ARestoredVersionReplacesTheNoteUnderItsNewName()
    {
        await SaveAsync("n1", "First", "one");
        await SaveAsync("n1", "First", "two");
        var version = (await _client.GetFromJsonAsync<JsonElement>("/api/notes/n1/snapshots"))[0].GetProperty("id").GetString();
        await WhileRenamedAsync("n1", () => Post($"/api/notes/n1/restore/{version}"));
        Assert.Contains("one", await File.ReadAllTextAsync(Assert.Single(await FilesOfAsync("n1"))));
    }

    [Fact]
    public async Task NewNotesWithTheSameTitleNeverShareAFile()
    {
        for (var round = 0; round < 10; round++)
        {
            var ids = Enumerable.Range(0, 12).Select(i => $"r{round}n{i}").ToList();
            await Task.WhenAll(ids.Select(id => SaveAsync(id, $"Groceries {round}", $"text of {id}")));
            foreach (var id in ids)
                Assert.Contains($"text of {id}", await File.ReadAllTextAsync(Assert.Single(await FilesOfAsync(id))));
        }
    }
}
