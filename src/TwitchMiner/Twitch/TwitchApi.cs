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

    /// <summary>Places a bet. Returns null on success, otherwise Twitch's error code.</summary>
    public async Task<string?> MakePredictionAsync(string eventId, string outcomeId, int points, string transactionId, CancellationToken ct)
    {
        var data = await gql.QueryAsync(GqlOperations.MakePrediction, new JsonObject
        {
            ["input"] = new JsonObject
            {
                ["eventID"] = eventId,
                ["outcomeID"] = outcomeId,
                ["points"] = points,
                ["transactionID"] = transactionId,
            },
        }, ct);
        if (data?["makePrediction"] is not { } result)
            return "no response";
        return result["error"]?["code"]?.GetValue<string>();
    }

    // === Drops ===

    public async Task<JsonNode?> GetInventoryAsync(CancellationToken ct)
    {
        var data = await gql.QueryAsync(GqlOperations.Inventory, new JsonObject { ["fetchRewardCampaigns"] = false }, ct);
        return data?["currentUser"]?["inventory"];
    }

    /// <summary>All campaigns from the drops page (summary only: id, name, game, status, dates).</summary>
    public async Task<JsonArray> GetDropsDashboardAsync(CancellationToken ct)
    {
        var data = await gql.QueryAsync(GqlOperations.ViewerDropsDashboard, new JsonObject { ["fetchRewardCampaigns"] = false }, ct);
        if (data?["currentUser"]?["dropCampaigns"] is JsonArray campaigns)
            return campaigns;
        logger.LogWarning("Drops dashboard: unexpected response {Data}", GqlClient.Truncate(data, 300));
        return [];
    }

    /// <summary>Full campaign details (drops, allowed channels, account link), batched.
    /// Despite the variable name, channelLogin must be the numeric user id: with the login Twitch returns null.</summary>
    public async Task<List<JsonNode>> GetCampaignDetailsAsync(IReadOnlyList<string> campaignIds, string userId, CancellationToken ct)
    {
        var result = new List<JsonNode>();
        foreach (var chunk in campaignIds.Chunk(20))
        {
            var items = chunk.Select(id => (GqlOperations.DropCampaignDetails,
                (JsonObject?)new JsonObject { ["dropID"] = id, ["channelLogin"] = userId })).ToList();
            foreach (var data in await gql.QueryBatchAsync(items, ct))
                if (data?["user"]?["dropCampaign"] is { } campaign)
                    result.Add(campaign);
        }
        return result;
    }

    public sealed record DirectoryStream(string ChannelId, string Login, string BroadcastId, int Viewers, string Title);

    /// <summary>Live streams of a game (category page), most viewers first.</summary>
    public async Task<List<DirectoryStream>> GetGameStreamsAsync(string slug, int limit, bool dropsEnabledOnly, CancellationToken ct)
    {
        var data = await gql.QueryAsync(GqlOperations.GameDirectory, new JsonObject
        {
            ["limit"] = limit,
            ["slug"] = slug,
            ["imageWidth"] = 50,
            ["includeCostreaming"] = false,
            ["options"] = new JsonObject
            {
                ["broadcasterLanguages"] = new JsonArray(),
                ["freeformTags"] = null,
                ["includeRestricted"] = new JsonArray("SUB_ONLY_LIVE"),
                ["recommendationsContext"] = new JsonObject { ["platform"] = "web" },
                ["sort"] = "VIEWER_COUNT",
                ["systemFilters"] = dropsEnabledOnly ? new JsonArray("DROPS_ENABLED") : new JsonArray(),
                ["tags"] = new JsonArray(),
                ["requestID"] = "JIRA-VXP-2397",
            },
            ["sortTypeIsRecency"] = false,
        }, ct);
        var result = new List<DirectoryStream>();
        if (data?["game"]?["streams"]?["edges"] is not JsonArray edges)
            return result;
        foreach (var edge in edges)
        {
            var node = edge?["node"];
            var broadcaster = node?["broadcaster"];
            if (node is null || broadcaster is null)
                continue;
            var id = Drops.DropCampaign.Str(broadcaster["id"]);
            var login = Drops.DropCampaign.Str(broadcaster["login"]);
            if (id is null || login is null)
                continue;
            result.Add(new DirectoryStream(id, login.ToLowerInvariant(), Drops.DropCampaign.Str(node["id"]) ?? "",
                node["viewersCount"]?.GetValue<int>() ?? 0, Drops.DropCampaign.Str(node["title"]) ?? ""));
        }
        return result;
    }

    /// <summary>Game name → URL slug ("Zenless Zone Zero" → "zenless-zone-zero").</summary>
    public async Task<string?> GetGameSlugAsync(string name, CancellationToken ct)
    {
        var data = await gql.QueryAsync(GqlOperations.GameRedirect, new JsonObject { ["name"] = name }, ct);
        return Drops.DropCampaign.Str(data?["game"]?["slug"]);
    }

    /// <summary>Claims a finished drop; returns Twitch's status ("ELIGIBLE_FOR_ALL", "DROP_INSTANCE_ALREADY_CLAIMED", ...),
    /// null if there was no answer.</summary>
    public async Task<string?> ClaimDropAsync(string dropInstanceId, CancellationToken ct)
    {
        var data = await gql.QueryAsync(GqlOperations.ClaimDropRewards, new JsonObject
        {
            ["input"] = new JsonObject { ["dropInstanceID"] = dropInstanceId },
        }, ct);
        return data?["claimDropRewards"]?["status"]?.GetValue<string>();
    }
}
