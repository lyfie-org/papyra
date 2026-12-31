using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Papyra.Api.Hubs;

namespace Papyra.Tests;

public sealed class OtherDevicesTests : IAsyncLifetime
{
    private sealed class Recorder : IHubContext<NotesHub>, IHubClients
    {
        public ConcurrentQueue<string> Told { get; } = new();
        public bool Stuck { get; set; }

        private sealed class To(Recorder recorder, string who) : IClientProxy
        {
            public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
            {
                var id = JsonSerializer.SerializeToElement(args[0], JsonSerializerOptions.Web).GetProperty("id").GetString();
                recorder.Told.Enqueue($"{method} {id} > {who}");
                return recorder.Stuck ? new TaskCompletionSource().Task : Task.CompletedTask;
            }
        }

        public IHubClients Clients => this;
        public IGroupManager Groups => throw new NotSupportedException();
        public IClientProxy All => new To(this, "all");
        public IClientProxy AllExcept(IReadOnlyList<string> excluded) => new To(this, "all");
        public IClientProxy Client(string connectionId) => new To(this, connectionId);

        IClientProxy IHubClients<IClientProxy>.Clients(IReadOnlyList<string> ids) => new To(this, string.Join(",", ids));
        public IClientProxy Group(string groupName) => new To(this, groupName);
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excluded) => new To(this, $"{groupName} except {string.Join(",", excluded)}");
        IClientProxy IHubClients<IClientProxy>.Groups(IReadOnlyList<string> groupNames) => new To(this, string.Join(",", groupNames));
        public IClientProxy User(string userId) => new To(this, $"user {userId}");
        public IClientProxy Users(IReadOnlyList<string> userIds) => new To(this, $"users {string.Join(",", userIds)}");
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "papyra-others-" + Guid.NewGuid().ToString("N"));
    private readonly Recorder _hub = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Development");
            b.UseSetting("Papyra:DataDir", _dir);
            b.ConfigureTestServices(s => s.AddSingleton<IHubContext<NotesHub>>(_hub));
        });
        _client = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await _client.PostSetupAsync(new SetupRequest(
            Username: "admin", Name: "Admin", Email: "a@b.c", Password: "hunter2!"))).StatusCode);
        _client.DefaultRequestHeaders.Add("X-Papyra-Connection", "tab-1");
        _hub.Told.Clear();
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        return Task.CompletedTask;
    }

    private Task<HttpResponseMessage> SaveAsync(string body, object? from = null) => _client.PutAsJsonAsync("/api/notes/n1",
        new { title = "T", tags = Array.Empty<string>(), pinned = false, archived = false, body, @base = from });

    private async Task ToldAsync(string expected, Func<Task<HttpResponseMessage>> act)
    {
        _hub.Told.Clear();
        var res = await act();
        Assert.True(res.IsSuccessStatusCode, $"{res.StatusCode}");
        Assert.Equal(expected, Assert.Single(_hub.Told, t => t.Contains("n1")));
    }

    [Fact]
    public async Task EveryChangeReachesTheOtherDevicesButNotTheSender()
    {
        const string others = "user:1 except tab-1";
        await ToldAsync($"NoteCreated n1 > {others}", () => SaveAsync("one"));
        await ToldAsync($"NoteUpdated n1 > {others}", () => SaveAsync("two"));
        await ToldAsync($"NoteUpdated n1 > {others}", () => _client.PostAsync("/api/notes/n1/trash", null));
        await ToldAsync($"NoteUpdated n1 > {others}", () => _client.PostAsync("/api/notes/n1/untrash", null));
        var version = (await _client.GetFromJsonAsync<JsonElement>("/api/notes/n1/snapshots"))[0].GetProperty("id").GetString();
        await ToldAsync($"NoteUpdated n1 > {others}", () => _client.PostAsync($"/api/notes/n1/restore/{version}", null));
        await ToldAsync($"NoteDeleted n1 > {others}", () => _client.DeleteAsync("/api/notes/n1"));
    }

    [Fact]
    public async Task WithoutAConnectionEveryoneOfThePersonsDevicesIsTold()
    {
        _client.DefaultRequestHeaders.Remove("X-Papyra-Connection");
        await ToldAsync("NoteCreated n1 > user 1", () => SaveAsync("one"));
    }

    [Fact]
    public async Task ADeviceThatStopsListeningNeverHoldsUpASave()
    {
        _hub.Stuck = true;
        var res = await SaveAsync("one").WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    [Fact]
    public async Task ARepeatedUploadThatChangesNothingTellsNobody()
    {
        await SaveAsync("one");
        _hub.Told.Clear();
        await SaveAsync("one", new { title = "T", pinned = false, archived = false, body = "" });
        Assert.DoesNotContain(_hub.Told, t => t.Contains("n1"));
    }
}
