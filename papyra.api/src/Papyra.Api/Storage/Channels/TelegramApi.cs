using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Papyra.Api.Storage.Capture;

namespace Papyra.Api.Storage.Channels;

/// <summary>A message the bot received (only private chats matter to Papyra).</summary>
public sealed record TelegramUpdate(
    long UpdateId, long? ChatId, string? ChatType, string? Text, string? Username, string? FirstName,
    TelegramImage? Image = null, string? Caption = null, bool Other = false, TelegramCallback? Callback = null,
    string? Voice = null);

public sealed record TelegramImage(string FileId, string? Name);

public sealed record TelegramCallback(string Id, string Data, long MessageId);

public sealed record TelegramBot(string Username, string Name);

public sealed record TelegramUpdates(IReadOnlyList<TelegramUpdate> Updates, string? Error, bool BadToken = false)
{
    public static TelegramUpdates Failed(string error, bool badToken = false) => new([], error, badToken);
}

/// <summary>
/// The few Telegram Bot API calls Papyra makes: who the bot is, send a message, and read what was sent to
/// the bot. The bot's token is part of every address, so it is the one thing that must never reach a log or an
/// error message; failures here are described in Papyra's own words.
/// </summary>
public sealed class TelegramApi(OutboundPolicy outbound)
{
    public const string DefaultBaseUrl = "https://api.telegram.org";

    /// <summary>Tests point this at a server on this machine; nothing else can.</summary>
    internal string BaseUrl { get; init; } = DefaultBaseUrl;

    private readonly Lazy<HttpClient> _longPoll = new(() => outbound.CreateClient(Timeout.InfiniteTimeSpan));

    // What came back, or why nothing did.
    private sealed record Reply(
        bool Ok, int Http, int Code, string? Description, int? RetryAfter, JsonElement? Result, string? Failure);

    private async Task<Reply> PostAsync(HttpClient client, string token, string method, object payload, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/bot{token}/{method}")
            {
                Content = JsonContent.Create(payload),
            };
            using var response = await client.SendAsync(request, ct);
            var http = (int)response.StatusCode;
            try
            {
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                var root = doc.RootElement;
                var ok = root.TryGetProperty("ok", out var okProp) && okProp.ValueKind == JsonValueKind.True;
                var code = root.TryGetProperty("error_code", out var c) && c.TryGetInt32(out var n) ? n : http;
                var description = root.TryGetProperty("description", out var d) ? d.GetString() : null;
                int? retryAfter = root.TryGetProperty("parameters", out var p)
                    && p.TryGetProperty("retry_after", out var r) && r.TryGetInt32(out var seconds) ? seconds : null;
                JsonElement? result = root.TryGetProperty("result", out var res) ? res.Clone() : null;
                return new Reply(ok, http, code, description, retryAfter, result, null);
            }
            catch (JsonException)
            {
                // A gateway page, not Telegram.
                return new Reply(false, http, http, null, null, null, $"Telegram answered with something unexpected ({http}).");
            }
        }
        catch (HttpRequestException ex) when (OutboundPolicy.IsBlocked(ex))
        {
            return new Reply(false, 0, 0, null, null, null, "Papyra is not allowed to reach Telegram from this server.");
        }
        catch (HttpRequestException)
        {
            // The exception text would carry the address, which contains the bot's token.
            return new Reply(false, 0, 0, null, null, null, "Papyra could not reach Telegram.");
        }
    }

    /// <summary>Asks Telegram who owns this token. Used to check it when an admin saves it.</summary>
    public async Task<(TelegramBot? Bot, string? Error)> GetMeAsync(string token, CancellationToken ct)
    {
        var reply = await PostAsync(outbound.Client, token, "getMe", new { }, ct);
        if (reply.Failure is not null) return (null, reply.Failure);
        if (!reply.Ok)
            return (null, reply.Code is 401 or 404
                ? "Telegram doesn't accept that token. Copy it again from BotFather."
                : $"Telegram refused the request ({reply.Code}).");
        var name = reply.Result?.TryGetProperty("username", out var u) == true ? u.GetString() : null;
        if (string.IsNullOrEmpty(name)) return (null, "Telegram didn't say which bot this is.");
        var first = reply.Result?.TryGetProperty("first_name", out var f) == true ? f.GetString() : null;
        return (new TelegramBot(name, first ?? name), null);
    }

    public async Task<ChannelSendResult> SendMessageAsync(
        string token, string chatId, string text, CancellationToken ct, string? undoData = null)
    {
        object chat = long.TryParse(chatId, out var numeric) ? numeric : chatId;
        var payload = new Dictionary<string, object> { ["chat_id"] = chat, ["text"] = text, ["disable_web_page_preview"] = true };
        if (undoData is not null)
            payload["reply_markup"] = new { inline_keyboard = new[] { new[] { new { text = "Undo", callback_data = undoData } } } };
        var reply = await PostAsync(outbound.Client, token, "sendMessage", payload, ct);

        if (reply.Failure is not null) return ChannelSendResult.Retry(reply.Failure);
        if (reply.Ok) return ChannelSendResult.Ok;

        return reply.Code switch
        {
            429 => ChannelSendResult.Retry("Telegram is limiting how fast Papyra can send.",
                reply.RetryAfter is { } s ? TimeSpan.FromSeconds(s) : null),
            // "Forbidden: bot was blocked by the user" / "user is deactivated": it won't heal on its own.
            403 => ChannelSendResult.Rejected(
                "Telegram says the bot can't message you any more — you may have blocked it. Unblock the bot and connect Telegram again."),
            400 when reply.Description?.Contains("chat not found", StringComparison.OrdinalIgnoreCase) == true =>
                ChannelSendResult.Rejected("Telegram can't find that chat. Connect Telegram again."),
            // The bot's own token was refused: that is the admin's to fix, so keep trying rather than give up on a person.
            401 or 404 => ChannelSendResult.Retry(
                "The Telegram bot's token was refused. An administrator should check it in Admin → Notifications."),
            408 or 409 => ChannelSendResult.Retry($"Telegram answered {reply.Code}."),
            >= 500 => ChannelSendResult.Retry($"Telegram had a problem ({reply.Code})."),
            _ => ChannelSendResult.Rejected($"Telegram refused the message ({reply.Code})."),
        };
    }

    public Task AnswerCallbackAsync(string token, string callbackId, string? text, CancellationToken ct) =>
        PostAsync(outbound.Client, token, "answerCallbackQuery", new { callback_query_id = callbackId, text = text ?? string.Empty }, ct);

    public Task EditMessageTextAsync(string token, long chatId, long messageId, string text, CancellationToken ct) =>
        PostAsync(outbound.Client, token, "editMessageText", new { chat_id = chatId, message_id = messageId, text }, ct);

    public async Task<byte[]?> DownloadFileAsync(string token, string fileId, int maxBytes, CancellationToken ct)
    {
        var reply = await PostAsync(outbound.Client, token, "getFile", new { file_id = fileId }, ct);
        if (!reply.Ok || reply.Result is not { } file || !file.TryGetProperty("file_path", out var p)) return null;
        var path = p.GetString();
        if (string.IsNullOrEmpty(path) || path.Contains("..", StringComparison.Ordinal) || path.Contains(':')) return null;
        return await CappedDownload.GetAsync(outbound.Client, $"{BaseUrl}/file/bot{token}/{path}", maxBytes, null, ct);
    }

    /// <summary>
    /// Waits up to <paramref name="holdSeconds"/> for messages sent to the bot, starting at <paramref name="offset"/>
    /// (everything before it is acknowledged and forgotten by Telegram).
    /// </summary>
    public async Task<TelegramUpdates> GetUpdatesAsync(string token, long offset, int holdSeconds, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(holdSeconds + 15));

        Reply reply;
        try
        {
            reply = await PostAsync(_longPoll.Value, token, "getUpdates",
                new { offset, timeout = holdSeconds, allowed_updates = new[] { "message", "callback_query" } }, limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return TelegramUpdates.Failed("Telegram did not answer in time.");
        }

        if (reply.Failure is not null) return TelegramUpdates.Failed(reply.Failure);
        if (!reply.Ok)
        {
            return reply.Code switch
            {
                401 or 404 => TelegramUpdates.Failed("Telegram doesn't accept the bot's token.", badToken: true),
                // Telegram allows one reader per bot: a webhook, or another Papyra using the same bot.
                409 => TelegramUpdates.Failed("Something else is already reading this bot's messages (a webhook, or another program using the same bot)."),
                _ => TelegramUpdates.Failed($"Telegram refused the request ({reply.Code})."),
            };
        }

        var updates = new List<TelegramUpdate>();
        if (reply.Result is { ValueKind: JsonValueKind.Array } items)
        {
            foreach (var item in items.EnumerateArray())
            {
                if (!item.TryGetProperty("update_id", out var idProp) || !idProp.TryGetInt64(out var updateId)) continue;
                updates.Add(Read(updateId, item));
            }
        }
        return new TelegramUpdates(updates, null);
    }

    private static TelegramUpdate Read(long updateId, JsonElement item)
    {
        TelegramCallback? callback = null;
        JsonElement message = default;
        if (item.TryGetProperty("callback_query", out var query))
        {
            if (query.TryGetProperty("message", out message) && Text(query, "id") is { } id && Text(query, "data") is { } data
                && message.TryGetProperty("message_id", out var mid) && mid.TryGetInt64(out var messageId))
                callback = new TelegramCallback(id, data, messageId);
        }
        else if (!item.TryGetProperty("message", out message)) message = default;
        if (message.ValueKind != JsonValueKind.Object) return new TelegramUpdate(updateId, null, null, null, null, null);

        long? chatId = null;
        string? chatType = null, username = null, firstName = null;
        if (message.TryGetProperty("chat", out var chat))
        {
            if (chat.TryGetProperty("id", out var cid) && cid.TryGetInt64(out var value)) chatId = value;
            chatType = Text(chat, "type");
            username = Text(chat, "username");
            firstName = Text(chat, "first_name");
        }
        if (item.TryGetProperty("callback_query", out _))
            return new TelegramUpdate(updateId, chatId, chatType, null, username, firstName, Callback: callback);

        var text = Text(message, "text");
        var image = Photo(message);
        var voice = message.TryGetProperty("voice", out var v)
            && !(v.TryGetProperty("file_size", out var size) && size.TryGetInt64(out var bytes) && bytes > CaptureSink.MaxAudioBytes)
                ? Text(v, "file_id")
                : null;
        var other = text is null && image is null && voice is null
            && new[] { "voice", "audio", "video", "video_note", "document", "sticker", "location", "contact", "poll" }
                .Any(kind => message.TryGetProperty(kind, out _));
        return new TelegramUpdate(updateId, chatId, chatType, text, username, firstName, image, Text(message, "caption"), other,
            Voice: voice);
    }

    private static TelegramImage? Photo(JsonElement message)
    {
        if (message.TryGetProperty("photo", out var sizes) && sizes.ValueKind == JsonValueKind.Array)
        {
            string? best = null;
            foreach (var size in sizes.EnumerateArray())
            {
                var bytes = size.TryGetProperty("file_size", out var fs) && fs.TryGetInt64(out var n) ? n : 0;
                if (bytes <= CaptureSink.MaxImageBytes && Text(size, "file_id") is { } id) best = id;
            }
            return best is null ? null : new TelegramImage(best, "photo");
        }
        if (message.TryGetProperty("document", out var document)
            && Text(document, "mime_type")?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true
            && Text(document, "file_id") is { } fileId)
            return new TelegramImage(fileId, Text(document, "file_name"));
        return null;
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
