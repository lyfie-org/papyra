using Microsoft.EntityFrameworkCore;
using Papyra.Api.Data;
using Papyra.Api.Features;
using Papyra.Api.Models;
using Papyra.Api.Storage.Channels;

namespace Papyra.Api.Storage.Capture;

public sealed record NtfyInboxAddress(int UserId, string Server, string Topic, string? Token)
{
    public string InboundTopic => Topic + NtfyInbox.Suffix;
    public override string ToString() => $"ntfy inbox of user {UserId}";
}

public static class NtfyInbox
{
    public const string Suffix = "-in";
    public const int MaxTopicLength = 64 - 3;

    public static bool TopicFits(string topic) =>
        topic.Length >= NtfyEndpoints.StrongTopicLength && topic.Length <= MaxTopicLength;
}

public sealed class CaptureLinks(
    IServiceScopeFactory scopes, InstanceConfigStore config, SecretBox secrets, CaptureSettingsStore settings)
{
    public static readonly IReadOnlyList<string> Receiving = [NotificationCatalog.Telegram, NotificationCatalog.Discord, NotificationCatalog.Ntfy];

    public async Task<bool> IsOnForServerAsync(string channel, CancellationToken ct)
    {
        await config.EnsureLoadedAsync(ct);
        return config.GetBool(ChannelKeys.Enabled(channel))
            && (channel != NotificationCatalog.Discord || DiscordChannel.DirectMessagesAvailable(config));
    }

    public async Task<int?> DiscordUserAsync(string discordUserId, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.ChannelDestinations.AsNoTracking()
            .Where(d => d.Channel == NotificationCatalog.Discord && d.Kind == DiscordChannel.DirectKind
                && d.Handle == discordUserId && d.Verified && d.Enabled)
            .OrderByDescending(d => d.CreatedUtc).Select(d => (int?)d.UserId).FirstOrDefaultAsync(ct);
    }

    public async Task<string?> DiscordTokenToListenWithAsync(CancellationToken ct)
    {
        if (!await IsOnForServerAsync(NotificationCatalog.Discord, ct)) return null;
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var people = await db.ChannelDestinations.AsNoTracking()
            .Where(d => d.Channel == NotificationCatalog.Discord && d.Kind == DiscordChannel.DirectKind && d.Verified && d.Enabled
                && db.Users.Any(u => u.Id == d.UserId && u.DisabledUtc == null && u.DeletionScheduledUtc == null))
            .Select(d => d.UserId).ToListAsync(ct);
        return people.Any(id => settings.Read(id.ToString()).For(NotificationCatalog.Discord).Accept)
            ? config.Get(ChannelKeys.DiscordBotToken)
            : null;
    }

    public async Task<ChannelDestination?> DestinationAsync(int userId, string channel, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.ChannelDestinations.AsNoTracking()
            .FirstOrDefaultAsync(d => d.UserId == userId && d.Channel == channel && d.Verified && d.Enabled, ct);
    }

    public async Task<int?> TelegramUserAsync(long chatId, CancellationToken ct)
    {
        var handle = chatId.ToString();
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.ChannelDestinations.AsNoTracking()
            .Where(d => d.Channel == NotificationCatalog.Telegram && d.Handle == handle && d.Verified && d.Enabled)
            .OrderByDescending(d => d.CreatedUtc).Select(d => (int?)d.UserId).FirstOrDefaultAsync(ct);
    }

    public string? NtfyTopic(ChannelDestination destination) => secrets.Open(destination.SecretSealed, "A saved ntfy topic");

    public async Task<IReadOnlyList<NtfyInboxAddress>> NtfyInboxesAsync(CancellationToken ct)
    {
        if (!await IsOnForServerAsync(NotificationCatalog.Ntfy, ct)) return [];
        var server = NtfyChannel.ServerUrl(config);
        var token = config.Get(ChannelKeys.NtfyToken) is { Length: > 0 } value ? value : null;

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await db.ChannelDestinations.AsNoTracking()
            .Where(d => d.Channel == NotificationCatalog.Ntfy && d.Verified && d.Enabled
                && db.Users.Any(u => u.Id == d.UserId && u.DisabledUtc == null && u.DeletionScheduledUtc == null))
            .ToListAsync(ct);

        var listening = rows
            .Select(d => (d.UserId, Topic: NtfyTopic(d)))
            .Where(d => d.Topic is not null && NtfyInbox.TopicFits(d.Topic))
            .ToList();
        var shared = listening.GroupBy(d => d.Topic, StringComparer.Ordinal).Where(g => g.Count() > 1)
            .Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        return listening
            .Where(d => !shared.Contains(d.Topic) && settings.Read(d.UserId.ToString()).For(NotificationCatalog.Ntfy).Accept)
            .Select(d => new NtfyInboxAddress(d.UserId, server, d.Topic!, token))
            .ToList();
    }
}
