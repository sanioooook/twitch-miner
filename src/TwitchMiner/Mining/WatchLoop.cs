using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TwitchMiner.Config;
using TwitchMiner.Watching;

namespace TwitchMiner.Mining;

/// <summary>
/// Every 20 s: picks the (at most two) channels to watch by priority, keeps their HLS playback
/// running and sends a minute-watched event per channel once a minute.
/// Twitch credits watch-time points on two channels at a time, and drops progress on one.
/// </summary>
public sealed class WatchLoop(
    ChannelRegistry registry,
    ChannelManager channels,
    HlsPlayback playback,
    SpadeReporter spade,
    Drops.DropsHunter hunter,
    IOptionsMonitor<MinerOptions> options,
    ILogger<WatchLoop> logger)
{
    private const int MaxWatched = 2;
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan StreamInfoMaxAge = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan OfflineCheckInterval = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MinuteWatchedInterval = TimeSpan.FromSeconds(60);

    private string[]? _watchedLogins;

    /// <summary>Logins currently watched (for the dashboard).</summary>
    public IReadOnlyList<string> WatchedLogins => _watchedLogins ?? [];

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await TickAsync(ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) // a timeout is no shutdown: log it, keep going
            {
                logger.LogError(ex, "Watch loop error");
            }
            await Task.Delay(Tick, ct);
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        var all = registry.All;
        var now = DateTimeOffset.UtcNow;

        // Keep stream info fresh: online channels every 10 min, offline ones as a PubSub fallback
        foreach (var channel in all)
        {
            var maxAge = channel.IsOnline ? StreamInfoMaxAge : OfflineCheckInterval;
            if (now - channel.StreamInfoAt > maxAge)
            {
                await channels.RefreshStreamAsync(channel, ct);
                await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(300, 800)), ct);
            }
        }

        var watched = Select(all, options.CurrentValue.Priority, hunter.IsEnabled, hunter.Target, now);
        playback.SetWatched(watched);

        var logins = watched.Select(c => c.Login).ToArray();
        if (_watchedLogins is null || !logins.SequenceEqual(_watchedLogins))
        {
            _watchedLogins = logins;
            logger.LogInformation("👀 Watching: {Channels}", logins.Length == 0 ? "nobody (no live channel to watch)" : string.Join(", ", watched));
        }

        foreach (var channel in watched)
        {
            if (now - channel.LastMinuteWatchedAt < MinuteWatchedInterval)
                continue;
            if (await spade.SendMinuteWatchedAsync(channel, ct))
            {
                if (channel.LastMinuteWatchedAt != default)
                    channel.MinutesWatched += (now - channel.LastMinuteWatchedAt).TotalMinutes;
                channel.LastMinuteWatchedAt = now;
            }
        }
    }

    /// <summary>Fills the watch slots by the priority rules, in order.</summary>
    /// <param name="huntingDrops">The drops hunter is on (drops.games set): only its target counts for Drops.</param>
    internal static List<Channel> Select(IReadOnlyCollection<Channel> all, IReadOnlyList<Priority> priorities,
        bool huntingDrops, Channel? dropsTarget, DateTimeOffset now)
    {
        // Skip channels that went live less than 30 s ago: the API may not have the broadcast yet.
        // Channels found by the drops hunter are only watched through the Drops priority.
        var candidates = all.Where(c => c.IsOnline && now - c.OnlineAt > TimeSpan.FromSeconds(30) && c.Source != ChannelSource.Drops
            && c.Settings.Watch != false)
            .OrderBy(c => c.Order).ToList();
        var selected = new List<Channel>(MaxWatched);

        void Take(IEnumerable<Channel> source)
        {
            foreach (var c in source)
            {
                if (selected.Count >= MaxWatched)
                    return;
                if (!selected.Contains(c))
                    selected.Add(c);
            }
        }

        foreach (var priority in priorities.Count > 0 ? priorities : [Priority.Streak, Priority.Drops, Priority.Order])
        {
            if (selected.Count >= MaxWatched)
                break;
            switch (priority)
            {
                case Priority.Order:
                    Take(candidates);
                    break;
                case Priority.Streak:
                    // The streak needs ~6 min of watching a stream started 30+ min after the last one ended
                    Take(candidates.Where(c => c.Settings.WatchStreak == true
                                               && c.WatchStreakMissing
                                               && (c.OfflineAt == default || c.OnlineAt - c.OfflineAt > TimeSpan.FromMinutes(30))
                                               && c.MinutesWatched < 7));
                    break;
                case Priority.Drops:
                    // Drops progress only counts on one channel at a time
                    if (huntingDrops)
                    {
                        if (dropsTarget is { IsOnline: true } target)
                            Take([target]);
                    }
                    else if (!selected.Any(c => c.HasDrops))
                        Take(candidates.Where(c => c.HasDrops).Take(1));
                    break;
                case Priority.Subscribed:
                    Take(candidates.Where(c => c.MultiplierFactor > 0).OrderByDescending(c => c.MultiplierFactor));
                    break;
                case Priority.PointsAscending:
                    Take(candidates.OrderBy(c => c.Points));
                    break;
                case Priority.PointsDescending:
                    Take(candidates.OrderByDescending(c => c.Points));
                    break;
            }
        }
        return selected;
    }
}
