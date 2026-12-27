using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Papyra.Api.Storage;

namespace Papyra.Tests;

public sealed class AccessBoundaryTests : IDisposable
{
    private const string Pw = "hunter2!hunter2";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "papyra-boundary-" + Guid.NewGuid().ToString("N"));
    private readonly WebApplicationFactory<Program> _factory;

    public AccessBoundaryTests()
    {
        Directory.CreateDirectory(_dir);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Development");
            b.UseSetting("Papyra:DataDir", _dir);
        });
    }

    public void Dispose()
    {
        _factory.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { return; }
    }

    private async Task<HttpClient> AdminAsync()
    {
        var client = _factory.CreateClient();
        var res = await client.PostSetupAsync(new SetupRequest(
            Username: "admin", Name: "Admin", Email: "admin@example.com", Password: Pw));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return client;
    }

    private async Task<HttpClient> MemberAsync(HttpClient admin, string username = "bea")
    {
        var made = await admin.PostAsJsonAsync("/api/auth/users", new ProvisionRequest(
            Username: username, Name: username, Email: $"{username}@example.com", Password: Pw, Role: "User"));
        Assert.Equal(HttpStatusCode.OK, made.StatusCode);
        var client = _factory.CreateClient();
        await client.LoginAsync(username, Pw);
        await TestAuth.CompleteForcedPasswordChangeAsync(client, Pw);
        return client;
    }

    private async Task<HttpClient> KeyAsync(HttpClient owner, string scope = "notes")
    {
        var made = await owner.PostAsJsonAsync("/api/keys", new ApiKeyWrite("script", await TestAuth.CodeAsync(owner), scope));
        Assert.Equal(HttpStatusCode.OK, made.StatusCode);
        var token = (await made.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-API-Key", token);
        return client;
    }

    private static async Task<int> RetentionAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<JsonElement>("/api/settings")).GetProperty("trashRetentionDays").GetInt32();

    [Fact]
    public async Task Only_an_administrator_changes_how_long_everyones_trash_is_kept()
    {
        var admin = await AdminAsync();
        var member = await MemberAsync(admin);
        var before = await RetentionAsync(member);

        foreach (var days in new[] { 0, -1 })
        {
            var res = await member.PutAsJsonAsync("/api/settings", new SettingsRequest(days));
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        }
        Assert.Equal(before, await RetentionAsync(member));

        var changed = await admin.PutAsJsonAsync("/api/settings", new SettingsRequest(7));
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.Equal(7, await RetentionAsync(member));
    }

    public static TheoryData<string, string> AccountRoutes => new()
    {
        { "GET", "/api/git" },
        { "PUT", "/api/git" },
        { "POST", "/api/git/test" },
        { "POST", "/api/git/sync" },
        { "POST", "/api/backups/generate" },
        { "POST", "/api/backups/restore" },
        { "POST", "/api/backups/restore-git" },
        { "PUT", "/api/settings" },
        { "GET", "/api/keys" },
        { "DELETE", "/api/keys/999" },
        { "GET", "/api/webhooks" },
        { "POST", "/api/webhooks" },
        { "PUT", "/api/auth/profile" },
        { "POST", "/api/auth/sessions/revoke-others" },
        { "GET", "/api/notifications/destinations" },
        { "PUT", "/api/capture/telegram" },
        { "POST", "/api/import/journal" },
        { "POST", "/api/import/dayone" },
        { "GET", "/api/auth/users" },
        { "POST", "/api/auth/users" },
        { "POST", "/api/auth/users/1/recovery-link" },
        { "GET", "/api/auth/smtp" },
        { "GET", "/api/instance-backup" },
        { "PUT", "/api/instance-backup" },
        { "GET", "/api/instance-backup/download" },
        { "GET", "/api/logs" },
        { "GET", "/api/jobs" },
        { "POST", "/api/system/prune-media" },
        { "POST", "/api/transcription/download" },
        { "PUT", "/api/ai/config" },
        { "GET", "/API/Git" },
    };

    [Fact]
    public async Task An_api_key_cannot_run_the_account_or_the_server()
    {
        var admin = await AdminAsync();
        var key = await KeyAsync(admin);

        var reached = new List<string>();
        foreach (var row in AccountRoutes)
        {
            var (method, path) = ((string)row[0], (string)row[1]);
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (method is "POST" or "PUT") request.Content = JsonContent.Create(new { });
            var res = await key.SendAsync(request);
            if (res.StatusCode != HttpStatusCode.Forbidden) reached.Add($"{method} {path} → {(int)res.StatusCode}");
        }

        Assert.True(reached.Count == 0, "A key reached:\n" + string.Join('\n', reached));
    }

    [Theory]
    [InlineData("/api/auth/me")]
    [InlineData("/api/notes")]
    [InlineData("/api/settings")]
    [InlineData("/api/collections")]
    [InlineData("/api/todos/due")]
    [InlineData("/api/search?q=hello")]
    public async Task A_notes_key_still_reads_notes(string path)
    {
        var key = await KeyAsync(await AdminAsync());

        Assert.Equal(HttpStatusCode.OK, (await key.GetAsync(path)).StatusCode);
    }

    [Fact]
    public async Task A_reset_link_never_follows_the_host_of_whoever_asked_for_it()
    {
        using var mail = new FakeSmtp();
        var admin = await AdminAsync();
        var saved = await admin.PutAsJsonAsync("/api/auth/smtp", new SmtpConfigWrite(
            Enabled: true, Host: "127.0.0.1", Port: mail.Port, UseSsl: false,
            Username: null, Password: null, FromAddress: "papyra@example.com", FromName: "Papyra", PublicUrl: null));
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/forgot-password")
        {
            Content = JsonContent.Create(new ForgotPasswordRequest("admin")),
        };
        request.Headers.Host = "attacker.example";
        Assert.Equal(HttpStatusCode.OK, (await _factory.CreateClient().SendAsync(request)).StatusCode);

        var text = await mail.WaitForAsync("reset-password");
        Assert.DoesNotContain("attacker.example", text);
        Assert.Matches(new Regex(@"http://localhost/reset-password\?token="), text);
    }

    private Task MailThroughAsync(FakeSmtp mail) =>
        _factory.Services.GetRequiredService<InstanceConfigStore>().SetAsync(new Dictionary<string, string?>
        {
            [SmtpKeys.Enabled] = "true",
            [SmtpKeys.Host] = "127.0.0.1",
            [SmtpKeys.Port] = mail.Port.ToString(),
            [SmtpKeys.FromAddress] = "papyra@example.com",
        });

    private async Task ForgotAsync(string host)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/forgot-password")
        {
            Content = JsonContent.Create(new ForgotPasswordRequest("admin")),
        };
        request.Headers.Host = host;
        Assert.Equal(HttpStatusCode.OK, (await _factory.CreateClient().SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task No_reset_link_is_sent_until_the_server_knows_its_own_address()
    {
        using var mail = new FakeSmtp();
        var admin = await AdminAsync();
        await MailThroughAsync(mail);

        await ForgotAsync("attacker.example");
        await Assert.ThrowsAsync<TimeoutException>(() => mail.WaitForAsync("reset-password", TimeSpan.FromSeconds(3)));

        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/auth/me")).StatusCode);
        await ForgotAsync("attacker.example");

        Assert.Contains("http://localhost/reset-password?token=", await mail.WaitForAsync("reset-password"));
    }

    [Fact]
    public async Task Only_an_administrators_visit_teaches_the_server_its_address()
    {
        var admin = await AdminAsync();
        var member = await MemberAsync(admin);
        var config = _factory.Services.GetRequiredService<InstanceConfigStore>();
        await config.SetAsync(new Dictionary<string, string?> { [ServerKeys.KnownOrigin] = "https://notes.example.com" });

        using var visit = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
        visit.Headers.Host = "elsewhere.example";
        Assert.Equal(HttpStatusCode.OK, (await member.SendAsync(visit)).StatusCode);

        Assert.Equal("https://notes.example.com", config.GetOrEmpty(ServerKeys.KnownOrigin));
    }

    private sealed class FakeSmtp : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly ConcurrentQueue<string> _messages = new();
        private readonly CancellationTokenSource _stop = new();

        public FakeSmtp()
        {
            _listener.Start();
            _ = AcceptAsync();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public async Task<string> WaitForAsync(string containing, TimeSpan? within = null)
        {
            var until = DateTime.UtcNow + (within ?? TimeSpan.FromSeconds(20));
            while (DateTime.UtcNow < until)
            {
                foreach (var message in _messages)
                    if (message.Contains(containing, StringComparison.Ordinal)) return message;
                await Task.Delay(100);
            }
            throw new TimeoutException($"No email mentioning '{containing}' arrived.");
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                    _ = ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token));
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using var _ = client;
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII);
            await using var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync("220 fake");
            while (await reader.ReadLineAsync() is { } line)
            {
                if (line.StartsWith("DATA", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("354 go");
                    var raw = new List<string>();
                    while (await reader.ReadLineAsync() is { } data && data != ".") raw.Add(data);
                    _messages.Enqueue(Decode(raw));
                    await writer.WriteLineAsync("250 ok");
                }
                else if (line.StartsWith("QUIT", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("221 bye");
                    return;
                }
                else
                {
                    await writer.WriteLineAsync("250 ok");
                }
            }
        }

        private static string Decode(List<string> lines)
        {
            var all = new StringBuilder();
            var encoding = "";
            var body = new List<string>();
            var inBody = false;

            void Flush()
            {
                if (encoding == "base64")
                {
                    var bytes = Convert.FromBase64String(string.Concat(body));
                    all.AppendLine(Encoding.UTF8.GetString(bytes));
                }
                else
                {
                    var joined = string.Join('\n', body).Replace("=\n", "");
                    all.AppendLine(Regex.Replace(joined, "=([0-9A-F]{2})",
                        m => ((char)Convert.ToByte(m.Groups[1].Value, 16)).ToString()));
                }
                body.Clear();
            }

            foreach (var line in lines)
            {
                if (line.StartsWith("--", StringComparison.Ordinal))
                {
                    Flush();
                    encoding = "";
                    inBody = false;
                }
                else if (!inBody)
                {
                    if (line.StartsWith("Content-Transfer-Encoding:", StringComparison.OrdinalIgnoreCase))
                        encoding = line[(line.IndexOf(':') + 1)..].Trim().ToLowerInvariant();
                    if (line.Length == 0) inBody = true;
                }
                else
                {
                    body.Add(line);
                }
            }
            Flush();
            return all.ToString();
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            _stop.Dispose();
        }
    }
}
