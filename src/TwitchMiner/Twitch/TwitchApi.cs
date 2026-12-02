using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using TwitchMiner.Mining;

namespace TwitchMiner.Twitch;

public sealed record StreamSnapshot(string BroadcastId, string Title, GameInfo? Game, int Viewers);

public sealed record PointsContext(int Balance, double MultiplierFactor, string? AvailableClaimId);

/// <summary>Typed wrappers over the GQL operations the miner uses.</summary>
public sealed class TwitchApi(GqlClient gql, ILogger<TwitchApi> logger)
{
    public async Task<string?> GetUserIdAsync(string login, CancellationToken ct)
    {
        var data = await gql.QueryAsync(GqlOperations.GetIdFromLogin, new JsonObject { ["login"] = login }, ct);
        return data?["user"]?["id"]?.GetValue<string>();
    }

    /// <summary>Logins the account follows, oldest follow first.</summary>
    public async Task<List<string>> GetFollowsAsync(CancellationToken ct)
    {
        var result = new List<string>();
        string? cursor = null;
        while (true)
        {
            var variables = new JsonObject { ["limit"] = 100, ["order"] = "ASC" };
            if (cursor is not null)
                variables["cursor"] = cursor;
            var follows = (await gql.QueryAsync(GqlOperations.ChannelFollows, variables, ct))?["user"]?["follows"];
            if (follows?["edges"] is not JsonArray edges)
                break;
            foreach (var edge in edges)
            {
                if (edge?["node"]?["login"]?.GetValue<string>() is { } login)
                    result.Add(login.ToLowerInvariant());
                cursor = edge?["cursor"]?.GetValue<string>();
            }
            if (follows["pageInfo"]?["hasNextPage"]?.GetValue<bool>() != true || cursor is null)
                break;
        }
        return result;
    }

    /// <summary>Null when the channel is offline (or the request failed: check <paramref name="failed"/>).</summary>
    public async Task<(StreamSnapshot? Stream, bool Failed)> GetStreamAsync(string login, CancellationToken ct)
    {
        var data = await gql.QueryAsync(GqlOperations.StreamInfo, new JsonObject { ["channel"] = login }, ct);
        var user = data?["user"];
        if (user is null)
            return (null, true);
        var stream = user["stream"];
        if (stream is null)
            return (null, false);

        var settings = user["broadcastSettings"];
        var game = settings?["game"] is JsonObject g && g["id"] is not null
            ? new GameInfo(
                g["id"]!.GetValue<string>(),
                g["name"]?.GetValue<string>() ?? "",
                g["displayName"]?.GetValue<string>() ?? g["name"]?.GetValue<string>() ?? "")
            : null;
        return (new StreamSnapshot(
            stream["id"]?.GetValue<string>() ?? "",
            settings?["title"]?.GetValue<string>()?.Trim() ?? "",
            game,
            stream["viewersCount"]?.GetValue<int>() ?? 0), false);
    }

    public async Task<PointsContext?> GetPointsContextAsync(string login, CancellationToken ct)
    {
        var data = await gql.QueryAsync(GqlOperations.ChannelPointsContext, new JsonObject { ["channelLogin"] = login }, ct);
        var points = data?["community"]?["channel"]?["self"]?["communityPoints"];
        if (points is null)
            return null;
        double factor = 0;
        if (points["activeMultipliers"] is JsonArray multipliers)
            factor = multipliers.Sum(m => m?["factor"]?.GetValue<double>() ?? 0);
        return new PointsContext(
            points["balance"]?.GetValue<int>() ?? 0,
            factor,
            points["availableClaim"]?["id"]?.GetValue<string>());
    }

    public Task ClaimBonusAsync(string channelId, string claimId, CancellationToken ct) =>
        gql.QueryAsync(GqlOperations.ClaimCommunityPoints, new JsonObject
        {
            ["input"] = new JsonObject { ["channelID"] = channelId, ["claimID"] = claimId },
        }, ct);

    public Task ClaimMomentAsync(string momentId, CancellationToken ct) =>
        gql.QueryAsync(GqlOperations.ClaimMoment, new JsonObject
        {
            ["input"] = new JsonObject { ["momentID"] = momentId },
        }, ct);

    public Task JoinRaidAsync(string raidId, CancellationToken ct) =>
        gql.QueryAsync(GqlOperations.JoinRaid, new JsonObject
        {
            ["input"] = new JsonObject { ["raidID"] = raidId },
        }, ct);

    /// <summary>Ids of drop campaigns this channel currently counts towards.</summary>
    public async Task<List<string>> GetChannelCampaignIdsAsync(string channelId, CancellationToken ct)
    {
        var data = await gql.QueryAsync(GqlOperations.AvailableDrops, new JsonObject { ["channelID"] = channelId }, ct);
        if (data?["channel"]?["viewerDropCampaigns"] is not JsonArray campaigns)
            return [];
        return campaigns.Select(c => c?["id"]?.GetValue<string>()).OfType<string>().ToList();
    }

    /// <summary>Signed token for the usher HLS playlist.</summary>
    public async Task<(string Signature, string Value)?> GetPlaybackTokenAsync(string login, CancellationToken ct)
    {
        var data = await gql.QueryAsync(GqlOperations.PlaybackAccessToken, new JsonObject
        {
            ["login"] = login,
            ["isLive"] = true,
            ["isVod"] = false,
            ["vodID"] = "",
            ["playerType"] = "site",
            ["platform"] = "web",
        }, ct);
        var token = data?["streamPlaybackAccessToken"];
        var signature = token?["signature"]?.GetValue<string>();
        var value = token?["value"]?.GetValue<string>();
        if (signature is null || value is null)
        {
            logger.LogDebug("No playback token for {Login}", login);
            return null;
        }
        return (signature, value);
    }

    // === Drops inventory ===

    public async Task<JsonNode?> GetInventoryAsync(CancellationToken ct)
    {
        var data = await gql.QueryAsync(GqlOperations.Inventory, new JsonObject { ["fetchRewardCampaigns"] = true }, ct);
        return data?["currentUser"]?["inventory"];
    }

    public async Task<bool> ClaimDropAsync(string dropInstanceId, CancellationToken ct)
    {
        var data = await gql.QueryAsync(GqlOperations.ClaimDropRewards, new JsonObject
        {
            ["input"] = new JsonObject { ["dropInstanceID"] = dropInstanceId },
        }, ct);
        var status = data?["claimDropRewards"]?["status"]?.GetValue<string>();
        return status is "ELIGIBLE_FOR_ALL" or "DROP_INSTANCE_ALREADY_CLAIMED";
    }
}
