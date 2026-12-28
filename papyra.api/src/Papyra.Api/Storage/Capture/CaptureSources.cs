using Papyra.Api.Storage.Channels;

namespace Papyra.Api.Storage.Capture;

public static class CaptureSources
{
    private const int First = -2_000_000_001;

    public static readonly IReadOnlyList<string> All =
        [NotificationCatalog.Telegram, NotificationCatalog.Discord, NotificationCatalog.Ntfy];

    public static CaptureActor ActorFor(string channel)
    {
        var index = All.ToList().IndexOf(channel);
        if (index < 0) throw new ArgumentException($"Not a capture channel: {channel}", nameof(channel));
        return new CaptureActor(First - index, ChannelDeliveryService.ChannelName(channel));
    }

    public static string? ContributorName(int contributor)
    {
        var index = (long)First - contributor;
        return index >= 0 && index < All.Count ? $"via {ChannelDeliveryService.ChannelName(All[(int)index])}" : null;
    }
}
