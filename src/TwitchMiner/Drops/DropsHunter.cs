using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TwitchMiner.Config;
using TwitchMiner.Mining;
using TwitchMiner.Twitch;

namespace TwitchMiner.Drops;

/// <summary>
/// Drops by category. Keeps the list of active campaigns for the configured games and makes
/// sure one channel that counts for them is being mined: one of your own channels if it
/// qualifies, otherwise a live channel from the game's category (drops-enabled filter).
/// Switches when the channel goes offline, changes game, or the campaign is done.
/// </summary>
public sealed class DropsHunter(
    TwitchApi api,
    AuthService auth,
    ChannelRegistry registry,
    ChannelManager channels,
    MinerPaths paths,
    IOptionsMonitor<MinerOptions> options,
    ILogger<DropsHunter> logger)
{
    private static readonly TimeSpan Tick = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan CampaignsMaxAge = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan ProgressMaxAge = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan TargetInfoMaxAge = TimeSpan.FromMinutes(2);
    /// <summary>After a failed search, wait before searching the same game's directory again.</summary>
    private static readonly TimeSpan SearchCooldown = TimeSpan.FromMinutes(5);

    private readonly ChannelSettings _huntedSettings = new()
    {
        ClaimBonus = true, ClaimMoments = true, ClaimDrops = true,
        FollowRaids = false, // a raid would take us to a channel that may not count
        WatchStreak = false,
        MakePredictions = false, // never bet on a stranger's channel
        Chat = ChatPresence.Never,
    };

    private List<DropCampaign> _campaigns = [];

    /// <summary>Campaigns of the configured games, with progress (for the dashboard).</summary>
    public IReadOnlyList<DropCampaign> Campaigns => _campaigns;
    private DateTimeOffset _campaignsAt;
    private DateTimeOffset _progressAt;
    private readonly Dictionary<string, DateTimeOffset> _searchedAt = [];
    private readonly Dictionary<string, string> _slugs = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _dirty;

    /// <summary>The channel currently farmed for drops (null = none / hunting off).</summary>
    public Channel? Target { get; private set; }

    /// <summary>Ids of campaigns for the configured games that can progress now.</summary>
    // What was last said in the console, so refreshes that change nothing stay in the file log only
    private readonly Dictionary<string, string> _announced = [];
    private string _announcedMissing = "";
    private readonly HashSet<string> _noChannelFor = [];

    public IReadOnlySet<string> WantedCampaignIds { get; private set; } = new HashSet<string>();

    public bool IsEnabled => options.CurrentValue.Drops.Games.Count > 0;

    /// <summary>Forces a campaign/inventory refresh on the next tick (after a claim, config change...).</summary>
    public void MarkDirty() => _dirty = true;

    /// <summary>Live progress from PubSub user-drop-events.</summary>
    public void OnProgress(string dropId, int minutes)
    {
        foreach (var campaign in _campaigns)
            foreach (var drop in campaign.Drops)
                if (drop.Id == dropId)
                {
                    drop.CurrentMinutes = minutes;
                    return;
                }
    }

    public string? DescribeDrop(string dropId)
    {
        foreach (var campaign in _campaigns)
            foreach (var drop in campaign.Drops)
                if (drop.Id == dropId)
                    return $"{campaign.Game.DisplayName}: {drop.Name}";
        return null;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (IsEnabled)
                    await TickAsync(ct);
                else if (Target is not null)
                    await ReleaseTargetAsync("drops hunting is off");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) // a timeout is no shutdown: log it, keep going
            {
                logger.LogError(ex, "Drops hunter error");
            }
            await Task.Delay(Tick, ct);
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var config = options.CurrentValue.Drops;

        if (_dirty || now - _campaignsAt > CampaignsMaxAge)
        {
            _dirty = false;
            await RefreshCampaignsAsync(config, ct);
            _progressAt = now;
        }
        else if (now - _progressAt > ProgressMaxAge)
        {
            await RefreshProgressAsync(ct);
            _progressAt = now;
        }

        var wanted = WantedCampaigns(config, now);
        WantedCampaignIds = wanted.Select(c => c.Id).ToHashSet();

        if (wanted.Count == 0)
        {
            await ReleaseTargetAsync("no drops left to farm for the configured games");
            return;
        }

        // Games in configured order, each with its earnable campaigns
        var games = wanted.GroupBy(c => c.Game.Id).Select(g => g.ToList()).ToList();
        var searchUpTo = games.Count;

        // Keep the current target while it still counts for a wanted campaign,
        // but look for a channel of a higher-priority game now and then
        if (Target is { } target)
        {
            if (now - target.StreamInfoAt > TargetInfoMaxAge)
                await channels.RefreshStreamAsync(target, ct);
            if (registry.GetById(target.Id) is not null && Counts(target, wanted))
            {
                searchUpTo = games.FindIndex(g => g[0].Game.Id == target.Game?.Id);
                if (searchUpTo <= 0)
                    return; // already on the top game
            }
            else
            {
                await ReleaseTargetAsync(target.IsOnline ? $"{target.Login} no longer counts for wanted drops" : $"{target.Login} went offline");
            }
        }

        foreach (var game in games.Take(searchUpTo))
        {
            // 1) One of the already mined channels
            var own = registry.All.Where(c => c.Settings.ClaimDrops == true && Counts(c, game))
                .OrderBy(c => c.Order).FirstOrDefault();
            // 2) Otherwise search the game's category (with a cooldown after a miss)
            var key = game[0].Game.Id;
            var found = own;
            if (found is null && !(_searchedAt.TryGetValue(key, out var at) && now - at < SearchCooldown))
            {
                found = await FindChannelAsync(game, config, ct);
                if (found is null)
                {
                    _searchedAt[key] = now;
                    logger.Log(_noChannelFor.Add(key) ? LogLevel.Information : LogLevel.Debug, "No live channel counts for {Game} drops right now, retrying in {Minutes} min",
                        game[0].Game.DisplayName, SearchCooldown.TotalMinutes);
                }
            }
            if (found is null)
                continue;
            _noChannelFor.Remove(key);

            if (Target is { } current && current.Id != found.Id)
                await ReleaseTargetAsync($"switching to higher-priority {game[0].Game.DisplayName}");
            SetTarget(found, wanted);
            return;
        }
    }

    /// <summary>Active, earnable campaigns of the configured games, in config order, closest drop first.</summary>
    private List<DropCampaign> WantedCampaigns(DropsOptions config, DateTimeOffset now) =>
        WantedCampaigns(_campaigns, config, now);

    internal static List<DropCampaign> WantedCampaigns(IEnumerable<DropCampaign> campaigns, DropsOptions config, DateTimeOffset now)
    {
        var result = new List<DropCampaign>();
        foreach (var name in config.Games)
        {
            result.AddRange(campaigns
                .Where(c => GameMatches(c, name) && c.CanEarn(now, config.RequireLinkedAccount))
                .OrderBy(c => c.MinutesToNextDrop(now))
                .ThenBy(c => c.EndAt));
        }
        return result.Distinct().ToList();
    }

    internal static bool GameMatches(DropCampaign c, string name) =>
        c.Game.DisplayName.Equals(name, StringComparison.OrdinalIgnoreCase)
        || c.Game.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
        || (c.GameSlug?.Equals(name, StringComparison.OrdinalIgnoreCase) ?? false);

    /// <summary>The channel is live, plays the campaign's game, is allowed, and Twitch lists the campaign for it.</summary>
    internal static bool Counts(Channel channel, List<DropCampaign> wanted) =>
        channel.IsOnline
        && channel.Game is not null
        && wanted.Any(c => c.Game.Id == channel.Game.Id
                           && c.AllowsChannel(channel.Id)
                           && channel.CampaignIds.Contains(c.Id));

    private async Task<Channel?> FindChannelAsync(List<DropCampaign> gameCampaigns, DropsOptions config, CancellationToken ct)
    {
        var game = gameCampaigns[0].Game;
        var candidates = new List<(string Id, string Login)>();

        // Campaigns limited to specific channels: those channels first
        foreach (var allowed in gameCampaigns.SelectMany(c => c.AllowedChannels).DistinctBy(a => a.Id))
            candidates.Add((allowed.Id, allowed.Login));

        // Any channel of the category counts if at least one campaign has no channel list
        var slug = await GetSlugAsync(gameCampaigns[0], ct);
        if (slug is not null)
        {
            var anyChannel = gameCampaigns.Any(c => c.AllowedChannels.Count == 0);
            var allowedIds = gameCampaigns.SelectMany(c => c.AllowedChannels).Select(a => a.Id).ToHashSet();
            var streams = await api.GetGameStreamsAsync(slug, config.DirectoryLimit, dropsEnabledOnly: true, ct);
            foreach (var s in streams)
                if ((anyChannel || allowedIds.Contains(s.ChannelId)) && candidates.All(c => c.Id != s.ChannelId))
                    candidates.Add((s.ChannelId, s.Login));
        }

        // Check candidates until one really counts (live, right game, campaign listed for the channel)
        var wantedIds = gameCampaigns.Select(c => c.Id).ToHashSet();
        var checkedCount = 0;
        foreach (var (id, login) in candidates)
        {
            if (++checkedCount > 15)
                break;
            var (stream, failed) = await api.GetStreamAsync(login, ct);
            if (failed || stream is null || stream.Game?.Id != game.Id)
                continue;
            var campaignIds = await api.GetChannelCampaignIdsAsync(id, ct);
            if (!campaignIds.Any(wantedIds.Contains))
                continue;

            var existing = registry.GetById(id);
            if (existing is not null)
            {
                await channels.RefreshStreamAsync(existing, ct);
                return existing;
            }
            var channel = await channels.AddAsync(login, _huntedSettings, order: 10_000, ChannelSource.Drops, ct);
            if (channel is not null)
                return channel;
            await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(300, 700)), ct);
        }
        return null;
    }

    private Task<string?> GetSlugAsync(DropCampaign campaign, CancellationToken ct) =>
        campaign.GameSlug is { Length: > 0 } slug ? Task.FromResult<string?>(slug) : GetSlugByNameAsync(campaign.Game.Name, ct);

    private async Task<string?> GetSlugByNameAsync(string name, CancellationToken ct)
    {
        if (_slugs.TryGetValue(name, out var cached))
            return cached;
        var found = await api.GetGameSlugAsync(name, ct);
        if (found is not null)
            _slugs[name] = found;
        else
            logger.LogWarning("Can't find the Twitch category of {Game}", name);
        return found;
    }

    internal static bool GameNameMatches(JsonNode? game, IEnumerable<string> names)
    {
        var values = new[] { DropCampaign.Str(game?["displayName"]), DropCampaign.Str(game?["name"]), DropCampaign.Str(game?["slug"]) };
        return names.Any(n => values.Any(v => v is not null && v.Equals(n, StringComparison.OrdinalIgnoreCase)));
    }

    private void SetTarget(Channel channel, List<DropCampaign> wanted)
    {
        Target = channel;
        var campaign = wanted.FirstOrDefault(c => channel.CampaignIds.Contains(c.Id) && c.Game.Id == channel.Game?.Id);
        var next = campaign?.EarnableDrops(DateTimeOffset.UtcNow)
            .OrderBy(d => d.RequiredMinutes - d.CurrentMinutes).FirstOrDefault();
        logger.LogInformation("🎯 Drops: farming {Campaign} on {Channel}{Next}", campaign?.ToString() ?? channel.Game?.DisplayName,
            channel.Login, next is null ? "" : $", next: {next.Name} {next.CurrentMinutes}/{next.RequiredMinutes} min");
    }

    private Task ReleaseTargetAsync(string reason)
    {
        if (Target is not { } target)
            return Task.CompletedTask;
        Target = null;
        logger.LogInformation("Drops: leaving {Channel} ({Reason})", target.Login, reason);
        if (target.Source == ChannelSource.Drops)
            channels.Remove(target);
        return Task.CompletedTask;
    }

    // === Campaign data ===

    private async Task RefreshCampaignsAsync(DropsOptions config, CancellationToken ct)
    {
        var dashboard = await api.GetDropsDashboardAsync(ct);
        var ids = new List<string>();
        foreach (var c in dashboard)
        {
            var status = DropCampaign.Str(c?["status"]);
            var game = c?["game"];
            var names = new[] { DropCampaign.Str(game?["displayName"]), DropCampaign.Str(game?["name"]), DropCampaign.Str(game?["slug"]) };
            if (status == "ACTIVE"
                && config.Games.Any(g => names.Any(n => n is not null && n.Trim().Equals(g.Trim(), StringComparison.OrdinalIgnoreCase)))
                && DropCampaign.Str(c?["id"]) is { } id)
                ids.Add(id);
        }

        // Campaigns already in progress count too, even if the drops page dropped them
        // (the old per-channel AvailableDrops fallback is gone: it only existed for the TV client, whose
        // drops page was empty, and it pulled in foreign campaigns whose details fail with "service error")
        var inventory = await api.GetInventoryAsync(ct);
        if (inventory?["dropCampaignsInProgress"] is JsonArray inProgress)
            foreach (var c in inProgress)
                if (DropCampaign.Str(c?["id"]) is { } id && !ids.Contains(id)
                    && GameNameMatches(c?["game"], config.Games))
                    ids.Add(id);

        var details = ids.Count == 0 ? [] : await api.GetCampaignDetailsAsync(ids, auth.State.UserId, ct);
        // Channel lists can bring campaigns of other games: keep only the configured ones
        var campaigns = details.Select(DropCampaign.Parse).OfType<DropCampaign>()
            .Where(c => config.Games.Any(g => GameMatches(c, g)))
            .ToList();
        logger.LogDebug("Dashboard: {Total} campaigns, {Matched} match the configured games, {Details} with details",
            dashboard.Count, ids.Count, details.Count);
        if (logger.IsEnabled(LogLevel.Debug))
            await DumpAsync("dashboard.json", dashboard, details, ct);
        _campaigns = campaigns;
        _campaignsAt = DateTimeOffset.UtcNow;
        await RefreshProgressAsync(ct);

        var now = DateTimeOffset.UtcNow;
        foreach (var c in campaigns)
        {
            var earnable = c.EarnableDrops(now).ToList();
            var state = !c.IsAccountLinked && config.RequireLinkedAccount ? "account not linked, skipped"
                : earnable.Count == 0 ? "nothing left to earn"
                : $"{earnable.Count} drop(s) to earn, next in {c.MinutesToNextDrop(now)} min";
            // Console gets it only when the state changes (not every refresh); the file log always
            var key = $"{c.IsAccountLinked}/{earnable.Count}";
            var level = _announced.GetValueOrDefault(c.Id) == key ? LogLevel.Debug : LogLevel.Information;
            _announced[c.Id] = key;
            logger.Log(level, "📅 Campaign {Campaign} (until {End:dd.MM HH:mm}): {State}", c, c.EndAt.ToLocalTime(), state);
            if (!c.IsAccountLinked && config.RequireLinkedAccount && c.AccountLinkUrl is { Length: > 0 } url)
                logger.Log(level, "   link the account here to farm it: {Url}", url);
        }
        var missing = string.Join(", ", config.Games.Where(g => !campaigns.Any(c => GameMatches(c, g))));
        if (missing.Length > 0)
            logger.Log(missing == _announcedMissing ? LogLevel.Debug : LogLevel.Information,
                "No active drops campaigns for: {Games}", missing);
        _announcedMissing = missing;
    }

    /// <summary>Debug aid: raw dashboard + details JSON in data/debug, to see what Twitch returned.</summary>
    private async Task DumpAsync(string name, JsonArray dashboard, List<JsonNode> details, CancellationToken ct)
    {
        try
        {
            var dir = Path.Combine(paths.DataDir, "debug");
            Directory.CreateDirectory(dir);
            var dump = new JsonObject
            {
                ["dashboard"] = dashboard.DeepClone(),
                ["details"] = new JsonArray(details.Select(d => (JsonNode?)d.DeepClone()).ToArray()),
            };
            await File.WriteAllTextAsync(Path.Combine(dir, name), dump.ToJsonString(), ct);
        }
        catch (IOException) { }
    }

    /// <summary>Merges inventory progress (minutes, claimed) into the known campaigns.</summary>
    private async Task RefreshProgressAsync(CancellationToken ct)
    {
        var inventory = await api.GetInventoryAsync(ct);
        if (inventory is null)
            return;

        var drops = _campaigns.SelectMany(c => c.Drops).ToDictionary(d => d.Id);
        if (inventory["dropCampaignsInProgress"] is JsonArray inProgress)
            foreach (var campaign in inProgress)
                if (campaign?["timeBasedDrops"] is JsonArray timeBased)
                    foreach (var d in timeBased)
                        if (DropCampaign.Str(d?["id"]) is { } id && drops.TryGetValue(id, out var drop))
                            DropCampaign.ApplySelf(drop, d?["self"]);

        // Drops of campaigns no longer "in progress" are only visible as awarded benefits
        if (inventory["gameEventDrops"] is JsonArray awarded)
        {
            var awardedAt = new Dictionary<string, DateTimeOffset>();
            foreach (var a in awarded)
                if (DropCampaign.Str(a?["id"]) is { } benefitId && DropCampaign.Date(a?["lastAwardedAt"]) is { } at)
                    awardedAt[benefitId] = at;
            foreach (var drop in drops.Values.Where(d => !d.IsClaimed && d.BenefitIds.Count > 0))
                if (drop.BenefitIds.All(b => awardedAt.TryGetValue(b, out var at) && at >= drop.StartAt && at < drop.EndAt))
                    drop.IsClaimed = true;
        }
    }
}
