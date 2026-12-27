using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using TwitchMiner.Notifications;
using TwitchMiner.Twitch;

namespace TwitchMiner.Mining;

/// <summary>Checks the drops inventory periodically, logs progress and claims finished drops.</summary>
public sealed class DropsClaimer(TwitchApi api, Drops.DropsHunter hunter, AccountNotifier notifier, ClaimedDrops claimed,
    ILogger<DropsClaimer> logger)
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);
    private readonly Dictionary<string, int> _lastMinutes = [];
    private readonly SemaphoreSlim _wake = new(0, 1);

    /// <summary>Drop instances already dealt with. Twitch's inventory can keep listing a claimed drop as unclaimed
    /// (the claim then answers DROP_INSTANCE_ALREADY_CLAIMED), which must not be claimed and logged every round.</summary>
    private readonly HashSet<string> _done = [];
    private readonly Lock _doneLock = new();

    public enum ClaimOutcome { Claimed, AlreadyClaimed, Failed }

    /// <summary>What a claim status from Twitch means.</summary>
    public static ClaimOutcome Outcome(string? status) => status switch
    {
        "ELIGIBLE_FOR_ALL" => ClaimOutcome.Claimed,
        "DROP_INSTANCE_ALREADY_CLAIMED" => ClaimOutcome.AlreadyClaimed,
        _ => ClaimOutcome.Failed,
    };

    /// <summary>
    /// Claims a drop instance once: a claimed, already claimed or refused instance isn't tried again by this
    /// process. Returns false if the instance had been dealt with before (nothing was sent).
    /// </summary>
    public async Task<bool> ClaimOnceAsync(string instanceId, string what, CancellationToken ct)
    {
        if (!TryBegin(instanceId))
            return false;
        var status = await api.ClaimDropAsync(instanceId, ct);
        Finish(instanceId, status);
        switch (Outcome(status))
        {
            case ClaimOutcome.Claimed:
                logger.LogInformation("📦 Claimed drop {Drop}", what);
                // Some old drops are "claimed" again after every restart: tell about each one once
                if (claimed.Add(instanceId))
                    notifier.Send(NotificationEvent.DropClaimed, null, "n.dropClaimed", [("drop", what)]);
                hunter.MarkDirty();
                break;
            case ClaimOutcome.AlreadyClaimed:
                logger.LogDebug("Drop {Drop} was already claimed (Twitch still lists it as unclaimed)", what);
                break;
            default:
                logger.LogWarning("Couldn't claim drop {Drop} ({Status}). Is the game account linked?", what, status ?? "no answer");
                break;
        }
        return true;
    }

    /// <summary>True if this instance hasn't been claimed by this process yet (and marks it as being claimed).</summary>
    internal bool TryBegin(string instanceId)
    {
        lock (_doneLock)
            return _done.Add(instanceId);
    }

    /// <summary>After a claim: with no answer from Twitch the instance may be tried again next round.</summary>
    internal void Finish(string instanceId, string? status)
    {
        if (status is null)
            lock (_doneLock)
                _done.Remove(instanceId);
    }

    /// <summary>
    /// A drop just reached its required minutes (PubSub drop-progress): check the inventory shortly
    /// instead of waiting for the next 10-minute round. Twitch doesn't always send drop-claim.
    /// </summary>
    public void CheckSoon()
    {
        if (_wake.CurrentCount == 0)
            _wake.Release();
    }

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await CheckAsync(ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) // a timeout is no shutdown: log it, keep going
            {
                logger.LogError(ex, "Drops inventory check failed");
            }
            if (await _wake.WaitAsync(Interval + TimeSpan.FromSeconds(Random.Shared.Next(-30, 30)), ct))
                await Task.Delay(TimeSpan.FromSeconds(30), ct); // let Twitch create the drop instance first
        }
    }

    public async Task CheckAsync(CancellationToken ct)
    {
        var inventory = await api.GetInventoryAsync(ct);
        if (inventory?["dropCampaignsInProgress"] is not JsonArray campaigns)
            return;

        foreach (var campaign in campaigns)
        {
            var campaignName = campaign?["name"]?.GetValue<string>() ?? "?";
            var game = campaign?["game"]?["displayName"]?.GetValue<string>()
                       ?? campaign?["game"]?["name"]?.GetValue<string>() ?? "?";
            if (campaign?["timeBasedDrops"] is not JsonArray drops)
                continue;

            foreach (var drop in drops)
            {
                var self = drop?["self"];
                if (drop is null || self is null)
                    continue;
                var dropId = drop["id"]?.GetValue<string>() ?? "";
                var name = drop["name"]?.GetValue<string>() ?? "?";
                var required = drop["requiredMinutesWatched"]?.GetValue<int>() ?? 0;
                var minutes = self["currentMinutesWatched"]?.GetValue<int>() ?? 0;
                var claimed = self["isClaimed"]?.GetValue<bool>() ?? false;
                var instanceId = self["dropInstanceID"]?.GetValue<string>();

                if (!claimed && instanceId is not null)
                {
                    if (await ClaimOnceAsync(instanceId, $"{name} ({game}: {campaignName})", ct))
                        await Task.Delay(TimeSpan.FromSeconds(Random.Shared.Next(3, 8)), ct);
                    continue;
                }

                if (!claimed && required > 0 && _lastMinutes.GetValueOrDefault(dropId, -1) != minutes)
                {
                    if (_lastMinutes.ContainsKey(dropId) || minutes > 0)
                        logger.LogInformation("⏳ {Game}: {Drop} {Minutes}/{Required} min ({Percent}%)",
                            game, name, minutes, required, minutes * 100 / required);
                    _lastMinutes[dropId] = minutes;
                }
            }
        }
    }
}
