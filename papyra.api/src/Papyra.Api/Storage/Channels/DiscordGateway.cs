using System.Net.WebSockets;
using System.Text.Json;

namespace Papyra.Api.Storage.Channels;

public enum DiscordGatewayEnd { Resume, StartAgain, Refused }

public sealed class DiscordGatewaySession
{
    public string? SessionId { get; set; }
    public string? ResumeUrl { get; set; }
    public long? Sequence { get; set; }

    public bool CanResume => SessionId is not null && ResumeUrl is not null && Sequence is not null;

    public void Clear() => (SessionId, ResumeUrl, Sequence) = (null, null, null);
}

public sealed class DiscordGateway(OutboundPolicy outbound)
{
    public const int DirectMessagesIntent = 1 << 12;
    private const int MaxFrameBytes = 1 << 20;

    private static readonly HashSet<int> RefusedCodes = [4004, 4010, 4011, 4012, 4013, 4014];
    private static readonly HashSet<int> ForgetCodes = [1000, 1001, 4007, 4009];

    private readonly Lazy<HttpClient> _upgrade = new(() => outbound.CreateClient(Timeout.InfiniteTimeSpan));

    private sealed class Connection(ClientWebSocket socket) : IDisposable
    {
        private readonly SemaphoreSlim _send = new(1, 1);
        public ClientWebSocket Socket { get; } = socket;
        public volatile bool Acknowledged = true;

        public async Task SendAsync(object payload, CancellationToken ct)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
            await _send.WaitAsync(ct);
            try { await Socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct); }
            finally { _send.Release(); }
        }

        public void Dispose()
        {
            Socket.Dispose();
            _send.Dispose();
        }
    }

    public async Task<DiscordGatewayEnd> RunAsync(
        string url, string token, DiscordGatewaySession session, Action ready, Action<string, JsonElement> dispatch,
        CancellationToken stop)
    {
        using var connection = new Connection(new ClientWebSocket());
        var socket = connection.Socket;
        using var beating = CancellationTokenSource.CreateLinkedTokenSource(stop);
        Task? heartbeat = null;
        try
        {
            var address = (session.CanResume ? session.ResumeUrl! : url).TrimEnd('/') + "/?v=10&encoding=json";
            await socket.ConnectAsync(new Uri(address), _upgrade.Value, stop);

            while (true)
            {
                using var frame = await ReceiveAsync(socket, stop);
                if (frame is null) return Closed(socket, session);
                var root = frame.RootElement;
                var op = root.GetProperty("op").GetInt32();
                var data = root.TryGetProperty("d", out var d) ? d : default;

                switch (op)
                {
                    case 10 when heartbeat is null:
                        var every = TimeSpan.FromMilliseconds(data.GetProperty("heartbeat_interval").GetInt32());
                        await connection.SendAsync(session.CanResume
                            ? new { op = 6, d = (object)new { token, session_id = session.SessionId, seq = session.Sequence } }
                            : new
                            {
                                op = 2,
                                d = (object)new
                                {
                                    token, intents = DirectMessagesIntent,
                                    properties = new { os = "linux", browser = "Papyra", device = "Papyra" },
                                },
                            }, stop);
                        heartbeat = HeartbeatAsync(connection, session, every, beating.Token);
                        break;

                    case 0:
                        if (root.TryGetProperty("s", out var s) && s.TryGetInt64(out var sequence)) session.Sequence = sequence;
                        var name = root.GetProperty("t").GetString() ?? string.Empty;
                        if (name == "READY")
                        {
                            session.SessionId = data.GetProperty("session_id").GetString();
                            session.ResumeUrl = data.GetProperty("resume_gateway_url").GetString();
                            ready();
                        }
                        else if (name == "RESUMED") ready();
                        else dispatch(name, data.Clone());
                        break;

                    case 1:
                        await connection.SendAsync(new { op = 1, d = session.Sequence }, stop);
                        break;

                    case 11:
                        connection.Acknowledged = true;
                        break;

                    case 7:
                        return DiscordGatewayEnd.Resume;

                    case 9:
                        if (data.ValueKind == JsonValueKind.True) return DiscordGatewayEnd.Resume;
                        session.Clear();
                        return DiscordGatewayEnd.StartAgain;
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or HttpRequestException or IOException or JsonException
            or KeyNotFoundException or InvalidOperationException or ObjectDisposedException
            || (ex is OperationCanceledException && !stop.IsCancellationRequested))
        {
            return session.CanResume ? DiscordGatewayEnd.Resume : DiscordGatewayEnd.StartAgain;
        }
        finally
        {
            await beating.CancelAsync();
            if (heartbeat is not null) await heartbeat;
            if (stop.IsCancellationRequested) session.Clear();
            socket.Abort();
        }
    }

    private static DiscordGatewayEnd Closed(ClientWebSocket socket, DiscordGatewaySession session)
    {
        var code = (int?)socket.CloseStatus ?? 0;
        if (RefusedCodes.Contains(code))
        {
            session.Clear();
            return DiscordGatewayEnd.Refused;
        }
        if (ForgetCodes.Contains(code)) session.Clear();
        return session.CanResume ? DiscordGatewayEnd.Resume : DiscordGatewayEnd.StartAgain;
    }

    private static async Task HeartbeatAsync(Connection connection, DiscordGatewaySession session, TimeSpan every, CancellationToken ct)
    {
        try
        {
            await Task.Delay(every * Random.Shared.NextDouble(), ct);
            while (true)
            {
                if (!connection.Acknowledged)
                {
                    connection.Socket.Abort();
                    return;
                }
                connection.Acknowledged = false;
                await connection.SendAsync(new { op = 1, d = session.Sequence }, ct);
                await Task.Delay(every, ct);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException
            or InvalidOperationException)
        {
        }
    }

    private static async Task<JsonDocument?> ReceiveAsync(ClientWebSocket socket, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        while (true)
        {
            var result = await socket.ReceiveAsync(chunk.AsMemory(), ct);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            if (buffer.Length + result.Count > MaxFrameBytes) throw new IOException("Frame too large.");
            buffer.Write(chunk, 0, result.Count);
            if (result.EndOfMessage) return JsonDocument.Parse(buffer.ToArray());
        }
    }
}
