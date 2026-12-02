using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using TwitchMiner.Twitch;

namespace TwitchMiner.Mining;

/// <summary>Checks the drops inventory periodically, logs progress and claims finished drops.</summary>
public sealed class DropsClaimer(TwitchApi api, Drops.DropsHunter hunter, ILogger<DropsClaimer> logger)
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);
    private readonly Dictionary<string, int> _lastMinutes = [];
    private readonly SemaphoreSlim _wake = new(0, 1);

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
            catch (Exception ex) when (ex is not OperationCanceledException)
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
                    var ok = await api.ClaimDropAsync(instanceId, ct);
                    if (ok)
                    {
                        logger.LogInformation("📦 Claimed drop {Drop} ({Game}: {Campaign})", name, game, campaignName);
                        hunter.MarkDirty();
                    }
                    else
                        logger.LogWarning("Couldn't claim drop {Drop} ({Game}). Is the game account linked?", name, game);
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
