using Microsoft.Extensions.Logging;
using TwitchMiner.PubSub;
using TwitchMiner.Twitch;

namespace TwitchMiner.Mining;

/// <summary>Reacts to PubSub events: points, bonus chests, stream up/down, raids, moments.</summary>
public sealed class PubSubHandler(
    PubSubPool pubSub,
    ChannelRegistry registry,
    ChannelManager channels,
    TwitchApi api,
    Drops.DropsHunter hunter,
    DropsClaimer claimer,
    Predictions.PredictionService predictions,
    Analytics.AnalyticsStore analytics,
    ILogger<PubSubHandler> logger)
{
    private static readonly TimeSpan StreamUpGrace = TimeSpan.FromMinutes(2);
    private readonly Dictionary<string, string> _joinedRaids = [];

    public async Task RunAsync(CancellationToken ct)
    {
        await foreach (var message in pubSub.Messages.ReadAllAsync(ct))
        {
            try
            {
                await HandleAsync(message, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Failed to handle {Topic} {Type}: {Message}", message.TopicName, message.Type,
                    GqlClient.Truncate(message.Message));
            }
        }
    }

    private async Task HandleAsync(PubSubMessage message, CancellationToken ct)
    {
        switch (message.TopicName)
        {
            case "community-points-user-v1":
                await HandlePointsAsync(message, ct);
                break;

            case "video-playback-by-id":
                var channel = registry.GetById(message.TopicId);
                if (channel is null)
                    break;
                switch (message.Type)
                {
                    case "stream-up":
                        channel.StreamUpAt = DateTimeOffset.UtcNow;
                        break;
                    case "stream-down":
                        if (channel.SetOffline())
                            logger.LogInformation("😴 {Channel} is offline", channel);
                        break;
                    case "viewcount":
                        // Live per PubSub; confirm via API once the stream-up grace period is over
                        if (!channel.IsOnline && DateTimeOffset.UtcNow - channel.StreamUpAt > StreamUpGrace)
                            await channels.RefreshStreamAsync(channel, ct);
                        break;
                }
                break;

            case "raid":
                if (message.Type != "raid_update_v2" || registry.GetById(message.TopicId) is not { } raider)
                    break;
                if (raider.Settings.FollowRaids != true)
                    break;
                var raidId = message.Message["raid"]?["id"]?.GetValue<string>();
                var target = message.Message["raid"]?["target_login"]?.GetValue<string>();
                if (raidId is null || _joinedRaids.GetValueOrDefault(raider.Id) == raidId)
                    break;
                _joinedRaids[raider.Id] = raidId;
                logger.LogInformation("🎭 Joining raid from {Channel} to {Target}", raider, target);
                await api.JoinRaidAsync(raidId, ct);
                break;

            case "user-drop-events":
                var dropId = message.Data?["drop_id"]?.GetValue<string>();
                if (message.Type == "drop-progress" && dropId is not null)
                {
                    var current = message.Data?["current_progress_min"]?.GetValue<int>() ?? 0;
                    var required = message.Data?["required_progress_min"]?.GetValue<int>() ?? 0;
                    hunter.OnProgress(dropId, current);
                    logger.LogDebug("Drop progress {Drop}: {Current}/{Required} min", hunter.DescribeDrop(dropId) ?? dropId,
                        current, required);
                    if (required > 0 && current >= required)
                        claimer.CheckSoon();
                }
                else if (message.Type == "drop-claim" && message.Data?["drop_instance_id"]?.GetValue<string>() is { } instanceId)
                {
                    var what = dropId is null ? null : hunter.DescribeDrop(dropId);
                    if (await api.ClaimDropAsync(instanceId, ct))
                        logger.LogInformation("📦 Claimed drop {Drop}", what ?? dropId);
                    else
                        logger.LogWarning("Couldn't claim drop {Drop}. Is the game account linked?", what ?? dropId);
                    hunter.MarkDirty();
                }
                break;

            case "predictions-channel-v1":
                predictions.OnChannelEvent(message, ct);
                break;

            case "predictions-user-v1":
                predictions.OnUserEvent(message);
                break;

            case "community-moments-channel-v1":
                if (message.Type == "active"
                    && registry.GetById(message.TopicId) is { Settings.ClaimMoments: true } momentChannel
                    && message.Data?["moment_id"]?.GetValue<string>() is { } momentId)
                {
                    logger.LogInformation("🎥 Claiming moment on {Channel}", momentChannel);
                    await api.ClaimMomentAsync(momentId, ct);
                }
                break;
        }
    }

    private async Task HandlePointsAsync(PubSubMessage message, CancellationToken ct)
    {
        var data = message.Data;
        if (data is null)
            return;
        var channelId = data["balance"]?["channel_id"]?.GetValue<string>()
                        ?? data["claim"]?["channel_id"]?.GetValue<string>()
                        ?? data["channel_id"]?.GetValue<string>();
        var channel = registry.GetById(channelId);
        if (channel is null)
            return;

        if (data["balance"]?["balance"] is { } balance)
            channel.Points = balance.GetValue<int>();

        switch (message.Type)
        {
            case "points-earned":
                var gain = data["point_gain"];
                var earned = gain?["total_points"]?.GetValue<int>() ?? 0;
                var reason = gain?["reason_code"]?.GetValue<string>() ?? "?";
                channel.AddHistory(reason, earned);
                analytics.RecordPoints(channel, reason);
                if (reason == "WATCH_STREAK")
                    analytics.Annotate(channel, reason, $"+{earned} - Watch Streak");
                logger.LogInformation("🚀 +{Earned} → {Channel} ({Reason})", earned, channel, reason);
                break;
            case "points-spent":
                analytics.RecordPoints(channel, "Spent");
                break;
            case "claim-available":
                if (channel.Settings.ClaimBonus == true && data["claim"]?["id"]?.GetValue<string>() is { } claimId)
                    await channels.ClaimBonusAsync(channel, claimId, ct);
                break;
        }
    }
}
