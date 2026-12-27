using Microsoft.Extensions.Logging;
using TwitchMiner.Config;
using TwitchMiner.Notifications;
using TwitchMiner.PubSub;
using TwitchMiner.Twitch;

namespace TwitchMiner.Mining;

/// <summary>Adds and removes channels at runtime and keeps their stream / points state fresh.</summary>
public sealed class ChannelManager(
    ChannelRegistry registry,
    TwitchApi api,
    PubSubPool pubSub,
    AccountNotifier notifier,
    ILogger<ChannelManager> logger)
{
    /// <summary>A stream back within this time is the same one after a hiccup: no second message.</summary>
    private static readonly TimeSpan Hiccup = TimeSpan.FromMinutes(15);
    private readonly HashSet<string> _reportedMissing = [];

    public async Task<Channel?> AddAsync(string login, ChannelSettings settings, int order, ChannelSource source, CancellationToken ct)
    {
        login = login.Trim().ToLowerInvariant();
        if (registry.GetByLogin(login) is { } existing)
        {
            existing.Settings = settings;
            existing.Order = order;
            return existing;
        }

        // Twitch now and then answers "user": null for an existing login, so ask twice
        var id = await api.GetUserIdAsync(login, ct);
        if (id is null)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
            id = await api.GetUserIdAsync(login, ct);
        }
        if (id is null)
        {
            // Retried every few minutes (it may have been a network problem): say it once
            lock (_reportedMissing)
            {
                if (_reportedMissing.Add(login))
                    logger.LogWarning("Channel {Login} does not exist or Twitch didn't answer, will try again", login);
                else
                    logger.LogDebug("Channel {Login} still not found", login);
            }
            return null;
        }

        var channel = new Channel(login, id, settings, order) { Source = source };
        if (!registry.TryAdd(channel))
            return registry.GetById(id);

        await RefreshPointsAsync(channel, ct);
        await RefreshStreamAsync(channel, ct, announce: false); // live already when the miner started: no news
        Subscribe(channel);
        // Green/red in the console like the Python miner (the color comes from the leading emoji)
        if (channel.IsOnline)
            logger.LogInformation("🥳 Mining {Channel}: online", channel);
        else
            logger.LogInformation("😴 Mining {Channel}: offline", channel);
        return channel;
    }

    public void Remove(Channel channel)
    {
        if (!registry.TryRemove(channel.Id, out _))
            return;
        foreach (var topic in ChannelTopics(channel))
            pubSub.Unlisten(topic);
        logger.LogInformation("Stopped mining {Login}", channel.Login);
    }

    private void Subscribe(Channel channel)
    {
        foreach (var topic in ChannelTopics(channel))
            pubSub.Listen(topic);
    }

    private static IEnumerable<Topic> ChannelTopics(Channel channel)
    {
        yield return new Topic("video-playback-by-id", channel.Id, false);
        yield return new Topic("raid", channel.Id, false);
        yield return new Topic("community-moments-channel-v1", channel.Id, false);
        // Always subscribed: whether to bet is checked against the channel's settings when a prediction opens
        yield return new Topic("predictions-channel-v1", channel.Id, false);
    }

    /// <summary>Balance, multipliers, and claims a bonus chest left unclaimed.</summary>
    public async Task RefreshPointsAsync(Channel channel, CancellationToken ct)
    {
        var context = await api.GetPointsContextAsync(channel.Login, ct);
        if (context is null)
            return;
        channel.Points = context.Balance;
        channel.MultiplierFactor = context.MultiplierFactor;
        if (context.AvailableClaimId is not null && channel.Settings.ClaimBonus == true)
            await ClaimBonusAsync(channel, context.AvailableClaimId, ct);
    }

    public async Task ClaimBonusAsync(Channel channel, string claimId, CancellationToken ct)
    {
        logger.LogInformation("🎁 Claiming bonus on {Channel}", channel);
        await api.ClaimBonusAsync(channel.Id, claimId, ct);
    }

    /// <summary>Asks the API whether the channel is live and what it streams.</summary>
    public async Task RefreshStreamAsync(Channel channel, CancellationToken ct, bool announce = true)
    {
        var (stream, failed) = await api.GetStreamAsync(channel.Login, ct);
        if (failed)
            return;
        channel.StreamInfoAt = DateTimeOffset.UtcNow;

        if (stream is null)
        {
            if (channel.SetOffline())
                logger.LogInformation("😴 {Channel} is offline", channel);
            return;
        }

        var gameChanged = channel.Game?.Id != stream.Game?.Id;
        channel.BroadcastId = stream.BroadcastId;
        channel.Title = stream.Title;
        channel.Game = stream.Game;
        if (channel.Settings.ClaimDrops == true && stream.Game is not null)
            channel.CampaignIds = await api.GetChannelCampaignIdsAsync(channel.Id, ct);
        else
            channel.CampaignIds = [];

        if (channel.SetOnline())
        {
            logger.LogInformation("🥳 {Channel} is live: {Game} | {Title}{Drops}", channel, stream.Game?.DisplayName, stream.Title,
                channel.CampaignIds.Count > 0 ? " [drops]" : "");
            // Channels borrowed for drops aren't the user's: their streams are no news either
            if (announce && channel.Source != ChannelSource.Drops && DateTimeOffset.UtcNow - channel.OfflineAt > Hiccup)
                notifier.Send(NotificationEvent.StreamOnline, channel.Login, "n.streamOnline", [("channel", channel.Login)],
                    string.Join(" | ", new[] { stream.Game?.DisplayName, stream.Title }.Where(s => !string.IsNullOrWhiteSpace(s))));
        }
        else if (gameChanged)
            logger.LogInformation("{Channel} switched to {Game}{Drops}", channel, stream.Game?.DisplayName,
                channel.CampaignIds.Count > 0 ? " [drops]" : "");
    }
}
