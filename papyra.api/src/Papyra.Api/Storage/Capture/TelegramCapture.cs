using Papyra.Api.Storage.Channels;

namespace Papyra.Api.Storage.Capture;

public sealed class TelegramCapture(CaptureRouter router, CaptureLinks links, TelegramApi api, ILogger<TelegramCapture> logger)
{
    public const string UndoPrefix = "u:";

    public async Task<bool> HandleAsync(TelegramUpdate update, long chatId, string token, CancellationToken ct)
    {
        if (await links.TelegramUserAsync(chatId, ct) is not { } userId) return false;

        var image = update.Image;
        var voice = update.Voice;
        var message = new CaptureMessage(
            userId, NotificationCatalog.Telegram, image is null && voice is null ? update.Text : update.Caption,
            image is null ? null : cancel => api.DownloadFileAsync(token, image.FileId, CaptureSink.MaxImageBytes, cancel),
            image?.Name, update.Other,
            voice is null ? null : cancel => api.DownloadFileAsync(token, voice, CaptureSink.MaxAudioBytes, cancel));
        if (await router.HandleAsync(message, ct) is not { } reply) return true;

        var sent = await api.SendMessageAsync(token, chatId.ToString(), reply.Text, ct,
            reply.UndoId is null ? null : UndoPrefix + reply.UndoId);
        if (sent.Outcome != ChannelOutcome.Sent) logger.LogInformation("A Telegram reply was not delivered: {Error}", sent.Error);
        return true;
    }

    public async Task UndoAsync(TelegramCallback callback, long chatId, string token, CancellationToken ct)
    {
        CaptureReply? reply = null;
        if (callback.Data.StartsWith(UndoPrefix, StringComparison.Ordinal)
            && await links.TelegramUserAsync(chatId, ct) is { } userId)
            reply = await router.UndoAsync(userId, NotificationCatalog.Telegram, callback.Data[UndoPrefix.Length..], ct);

        await api.AnswerCallbackAsync(token, callback.Id, reply?.Text, ct);
        if (reply is not null) await api.EditMessageTextAsync(token, chatId, callback.MessageId, reply.Text, ct);
    }
}
