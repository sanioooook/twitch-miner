using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TwitchMiner.Config;
using TwitchMiner.PubSub;
using TwitchMiner.Twitch;
using TwitchMiner.Watching;

namespace TwitchMiner.Mining;

/// <summary>Logs in, loads channels, then runs all loops until shutdown.</summary>
public sealed class MinerWorker(
    AuthService auth,
    TwitchApi api,
    ChannelRegistry registry,
    ChannelManager channels,
    PubSubPool pubSub,
    PubSubHandler pubSubHandler,
    WatchLoop watchLoop,
    HlsPlayback playback,
    DropsClaimer drops,
    Drops.DropsHunter hunter,
    Chat.IrcChat chat,
    Analytics.AnalyticsStore analytics,
    IOptionsMonitor<MinerOptions> options,
    ILogger<MinerWorker> logger) : BackgroundService
{
    private static readonly TimeSpan PointsRefreshInterval = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan FollowsRefreshInterval = TimeSpan.FromHours(1);

    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly Lock _reloadLock = new();
    private CancellationTokenSource? _reloadPending;
    private List<string> _follows = [];
    private DateTimeOffset _followsAt;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            await RunAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            await pubSub.DisposeAsync();
            PrintSummary();
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var user = await auth.EnsureLoggedInAsync(ct);
        pubSub.Listen(new Topic("community-points-user-v1", user.UserId, true));
        pubSub.Listen(new Topic("user-drop-events", user.UserId, true));
        pubSub.Listen(new Topic("predictions-user-v1", user.UserId, true));

        var handlerTask = pubSubHandler.RunAsync(ct);
        await SyncChannelsAsync(ct);

        foreach (var channel in registry.All.Where(c => c.Source != ChannelSource.Drops))
            analytics.RecordPoints(channel, "Start");

        if (registry.All.Count == 0)
            logger.LogWarning("No channels to mine: add some to \"channels\" in config.json or set \"followers\": true");

        // Config edits add/remove channels on the fly
        using var reload = options.OnChange(OnConfigChanged);
        // One save often fires the file watcher twice: wait a second and handle the burst once
        void OnConfigChanged(MinerOptions _)
        {
            CancellationTokenSource debounce;
            lock (_reloadLock)
            {
                _reloadPending?.Cancel();
                _reloadPending = debounce = CancellationTokenSource.CreateLinkedTokenSource(ct);
            }
            Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), debounce.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                logger.LogInformation("config.json changed, syncing channels");
                hunter.MarkDirty();
                await SyncChannelsSafeAsync(ct);
            }, ct);
        }

        await Task.WhenAll(
            handlerTask,
            watchLoop.RunAsync(ct),
            playback.RunAsync(ct),
            drops.RunAsync(ct),
            hunter.RunAsync(ct),
            chat.RunAsync(ct),
            PeriodicAsync(ct));
    }

    private async Task PeriodicAsync(CancellationToken ct)
    {
        var lastPoints = DateTimeOffset.UtcNow;
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromMinutes(1), ct);
            var now = DateTimeOffset.UtcNow;
            if (now - lastPoints > PointsRefreshInterval)
            {
                lastPoints = now;
                foreach (var channel in registry.All.Where(c => c.IsOnline))
                {
                    await channels.RefreshPointsAsync(channel, ct);
                    await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(300, 800)), ct);
                }
            }
            if (options.CurrentValue.Followers && now - _followsAt > FollowsRefreshInterval)
                await SyncChannelsSafeAsync(ct);
        }
    }

    private async Task SyncChannelsSafeAsync(CancellationToken ct)
    {
        try
        {
            await SyncChannelsAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Channel sync failed");
        }
    }

    /// <summary>Makes the mined set match config (+ followers): adds new channels, drops removed ones.</summary>
    private async Task SyncChannelsAsync(CancellationToken ct)
    {
        await _syncLock.WaitAsync(ct);
        try
        {
            var config = options.CurrentValue;
            var blacklist = config.Blacklist.Select(b => b.Trim().ToLowerInvariant()).ToHashSet();
            // A disabled channel stays off even when it is also followed
            blacklist.UnionWith(config.Channels.Where(c => !c.Enabled).Select(c => c.Login.Trim().ToLowerInvariant()));

            var desired = new List<(string Login, ChannelSettings Settings, ChannelSource Source)>();
            foreach (var entry in config.Channels.Where(c => c.Enabled && !string.IsNullOrWhiteSpace(c.Login)))
            {
                var login = entry.Login.Trim().ToLowerInvariant();
                if (!blacklist.Contains(login) && desired.All(d => d.Login != login))
                    desired.Add((login, (entry.Settings ?? new()).MergeOver(config.Defaults), ChannelSource.Config));
            }

            if (config.Followers)
            {
                if (DateTimeOffset.UtcNow - _followsAt > FollowsRefreshInterval)
                {
                    _follows = await api.GetFollowsAsync(ct);
                    _followsAt = DateTimeOffset.UtcNow;
                    logger.LogInformation("📋 {Count} followed channels", _follows.Count);
                }
                foreach (var login in _follows)
                    if (!blacklist.Contains(login) && desired.All(d => d.Login != login))
                        desired.Add((login, new ChannelSettings().MergeOver(config.Defaults), ChannelSource.Followers));
            }

            var desiredLogins = desired.Select(d => d.Login).ToHashSet();
            foreach (var channel in registry.All.Where(c => c.Source != ChannelSource.Drops && !desiredLogins.Contains(c.Login)))
                channels.Remove(channel);

            var isFirstLoad = registry.All.Count == 0;
            if (isFirstLoad && desired.Count > 0)
                logger.LogInformation("Loading {Count} channels...", desired.Count);
            for (var i = 0; i < desired.Count; i++)
            {
                var (login, settings, source) = desired[i];
                var existing = registry.GetByLogin(login);
                if (existing is not null)
                {
                    existing.Settings = settings;
                    existing.Order = i;
                    existing.Source = source;
                    continue;
                }
                await channels.AddAsync(login, settings, i, source, ct);
                await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(300, 700)), ct);
            }
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private void PrintSummary()
    {
        foreach (var channel in registry.All.Where(c => !c.History.IsEmpty))
        {
            var parts = channel.History.OrderBy(h => h.Key).Select(h => $"{h.Key} {h.Value.Count}x +{h.Value.Amount}");
            logger.LogInformation("{Channel}: {History}", channel, string.Join("; ", parts));
        }
    }
}
