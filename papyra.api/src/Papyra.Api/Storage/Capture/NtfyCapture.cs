using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Papyra.Api.Storage.Channels;

namespace Papyra.Api.Storage.Capture;

public enum NtfyStreamEnd { Ended, Failed, Refused }

public sealed partial class NtfyCapture(
    CaptureRouter router, CaptureLinks links, CaptureSettingsStore settings, OutboundPolicy outbound, TimeProvider clock,
    ILogger<NtfyCapture> logger) : BackgroundService
{
    public const string UndoPrefix = "u:";
    private const int MaxLongTextBytes = 4 * CaptureRouter.MaxTextLength;

    private static readonly TimeSpan Silence = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan SyncEvery = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SyncAgainAfterFailure = TimeSpan.FromSeconds(3);

    private readonly Dictionary<NtfyInboxAddress, (CancellationTokenSource Stop, Task Reading)> _streams = [];
    private readonly ConcurrentDictionary<int, string> _problems = new();
    private readonly SemaphoreSlim _nudge = new(0, 1);
    private readonly Lazy<HttpClient> _stream = new(() => outbound.CreateClient(Timeout.InfiniteTimeSpan));

    [GeneratedRegex("^u:([0-9a-f]{12})$")]
    private static partial Regex UndoMessage();

    public string? Problem(int userId) => _problems.GetValueOrDefault(userId);

    public void Nudge()
    {
        try { _nudge.Release(); }
        catch (SemaphoreFullException) { }
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try
        {
            await _nudge.WaitAsync(TimeSpan.FromSeconds(15), stop);
            while (!stop.IsCancellationRequested)
            {
                var wait = SyncEvery;
                try { await SyncAsync(stop); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning("Looking for ntfy inboxes failed ({Type})", ex.GetType().Name);
                    wait = SyncAgainAfterFailure;
                }
                await _nudge.WaitAsync(wait, stop);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            foreach (var (_, stream) in _streams) await stream.Stop.CancelAsync();
            await Task.WhenAll(_streams.Values.Select(s => s.Reading));
            _streams.Clear();
        }
    }

    internal async Task SyncAsync(CancellationToken stop)
    {
        var wanted = (await links.NtfyInboxesAsync(stop)).ToHashSet();
        foreach (var gone in _streams.Keys.Where(k => !wanted.Contains(k)).ToList())
        {
            var stream = _streams[gone];
            await stream.Stop.CancelAsync();
            await stream.Reading;
            stream.Stop.Dispose();
            _streams.Remove(gone);
            _problems.TryRemove(gone.UserId, out _);
            settings.SetNtfyCursor(gone.UserId.ToString(), null);
        }
        foreach (var inbox in wanted.Where(w => !_streams.ContainsKey(w)))
        {
            var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop);
            _streams[inbox] = (cancel, Task.Run(() => ListenAsync(inbox, cancel.Token), CancellationToken.None));
        }
    }

    private async Task ListenAsync(NtfyInboxAddress inbox, CancellationToken stop)
    {
        var failures = 0;
        while (!stop.IsCancellationRequested)
        {
            NtfyStreamEnd end;
            try { end = await ReadOnceAsync(inbox, stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                logger.LogWarning("Listening to an ntfy inbox failed ({Type})", ex.GetType().Name);
                end = NtfyStreamEnd.Failed;
            }

            failures = end == NtfyStreamEnd.Ended ? 0 : failures + 1;
            var wait = end == NtfyStreamEnd.Refused ? TimeSpan.FromMinutes(5)
                : TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, Math.Min(failures, 5))));
            try { await Task.Delay(wait, stop); }
            catch (OperationCanceledException) { return; }
        }
    }

    internal async Task<NtfyStreamEnd> ReadOnceAsync(NtfyInboxAddress inbox, CancellationToken stop)
    {
        var uid = inbox.UserId.ToString();
        var cursor = settings.Read(uid).NtfyCursor;
        if (cursor is null)
        {
            cursor = clock.GetUtcNow().ToUnixTimeSeconds().ToString();
            settings.SetNtfyCursor(uid, cursor);
        }

        using var quiet = CancellationTokenSource.CreateLinkedTokenSource(stop);
        quiet.CancelAfter(Silence);
        var opened = false;
        try
        {
            using var request = Request(HttpMethod.Get, inbox, $"{inbox.Server}/{inbox.InboundTopic}/json?since={Uri.EscapeDataString(cursor)}");
            using var response = await _stream.Value.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, quiet.Token);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                _problems[inbox.UserId] = "refused";
                return NtfyStreamEnd.Refused;
            }
            if (!response.IsSuccessStatusCode)
            {
                _problems[inbox.UserId] = "unreachable";
                return NtfyStreamEnd.Failed;
            }

            await using var body = await response.Content.ReadAsStreamAsync(quiet.Token);
            using var reader = new StreamReader(body, Encoding.UTF8);
            _problems.TryRemove(inbox.UserId, out _);
            opened = true;
            while (await reader.ReadLineAsync(quiet.Token) is { } line)
            {
                quiet.CancelAfter(Timeout.InfiniteTimeSpan);
                if (Parse(line) is { } message && !settings.Read(uid).NtfySeen.Contains(message.Id))
                {
                    try { await HandleAsync(inbox, message); }
                    catch (Exception ex)
                    {
                        logger.LogWarning("An ntfy message could not be handled ({Type})", ex.GetType().Name);
                    }
                    settings.MarkNtfyHandled(uid, message.Id);
                }
                stop.ThrowIfCancellationRequested();
                quiet.CancelAfter(Silence);
            }
            return NtfyStreamEnd.Ended;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException
            || (ex is OperationCanceledException && !stop.IsCancellationRequested))
        {
            if (opened) return NtfyStreamEnd.Ended;
            _problems[inbox.UserId] = "unreachable";
            return NtfyStreamEnd.Failed;
        }
    }

    private sealed record Attachment(string Name, string Url, string? Type);

    private sealed record Incoming(string Id, string Text, Attachment? File);

    private static Incoming? Parse(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (Value(root, "event") != "message" || Value(root, "id") is not { } id) return null;
            var file = root.TryGetProperty("attachment", out var a) && Value(a, "url") is { } url
                ? new Attachment(Value(a, "name") ?? "file", url, Value(a, "type"))
                : null;
            return new Incoming(id, Value(root, "message") ?? string.Empty, file);
        }
        catch (JsonException) { return null; }

        static string? Value(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : null;
    }

    private async Task HandleAsync(NtfyInboxAddress inbox, Incoming incoming)
    {
        var ct = CancellationToken.None;
        if (!(await links.NtfyInboxesAsync(ct)).Contains(inbox)) return;

        var undo = UndoMessage().Match(incoming.Text.Trim());
        var reply = undo.Success
            ? await router.UndoAsync(inbox.UserId, NotificationCatalog.Ntfy, undo.Groups[1].Value, ct)
            : await router.HandleAsync(await MessageAsync(inbox, incoming, ct), ct);
        if (reply is not null) await PublishAsync(inbox, reply, ct);
    }

    private async Task<CaptureMessage> MessageAsync(NtfyInboxAddress inbox, Incoming incoming, CancellationToken ct)
    {
        const string channel = NotificationCatalog.Ntfy;
        if (incoming.File is not { } file) return new CaptureMessage(inbox.UserId, channel, incoming.Text);

        var ours = file.Url.StartsWith(inbox.Server + "/", StringComparison.OrdinalIgnoreCase);
        var note = incoming.Text == $"You received a file: {file.Name}" ? null : incoming.Text;
        if (ours && file.Type?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true)
            return new CaptureMessage(inbox.UserId, channel, note,
                cancel => CappedDownload.GetAsync(outbound.Client, file.Url, CaptureSink.MaxImageBytes, inbox.Token, cancel), file.Name);

        if (ours && file.Type?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true)
            return new CaptureMessage(inbox.UserId, channel, note,
                Voice: cancel => CappedDownload.GetAsync(outbound.Client, file.Url, CaptureSink.MaxAudioBytes, inbox.Token, cancel));

        if (ours && file.Name == "attachment.txt"
            && await CappedDownload.GetAsync(outbound.Client, file.Url, MaxLongTextBytes, inbox.Token, ct) is { } bytes)
            return new CaptureMessage(inbox.UserId, channel, Encoding.UTF8.GetString(bytes));

        return new CaptureMessage(inbox.UserId, channel, null, Unsupported: true);
    }

    private static HttpRequestMessage Request(HttpMethod method, NtfyInboxAddress inbox, string url)
    {
        var request = new HttpRequestMessage(method, url);
        if (inbox.Token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", inbox.Token);
        return request;
    }

    private async Task PublishAsync(NtfyInboxAddress inbox, CaptureReply reply, CancellationToken ct)
    {
        try
        {
            using var request = Request(HttpMethod.Post, inbox, $"{inbox.Server}/{inbox.Topic}");
            request.Content = new StringContent(reply.Text, Encoding.UTF8, "text/plain");
            request.Headers.TryAddWithoutValidation("Title", "Papyra");
            request.Headers.TryAddWithoutValidation("Priority", "low");
            if (reply.UndoId is not null)
                request.Headers.TryAddWithoutValidation("Actions",
                    $"http, Undo, {inbox.Server}/{inbox.InboundTopic}, body={UndoPrefix}{reply.UndoId}, clear=true");
            using var response = await outbound.Client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) logger.LogInformation("An ntfy reply was refused ({Status})", (int)response.StatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogInformation("An ntfy reply could not be sent ({Type})", ex.GetType().Name);
        }
    }
}
