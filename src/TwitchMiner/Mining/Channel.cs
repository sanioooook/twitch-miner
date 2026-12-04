using System.Collections.Concurrent;
using TwitchMiner.Config;

namespace TwitchMiner.Mining;

public sealed record GameInfo(string Id, string Name, string DisplayName);

/// <summary>Live state of one mined channel. Mutated from the PubSub and the watch loop, so keep updates small.</summary>
public sealed class Channel(string login, string id, ChannelSettings settings, int order)
{
    public string Login { get; } = login;
    public string Id { get; } = id;
    public ChannelSettings Settings { get; set; } = settings;
    /// <summary>Position in config (lower = higher priority for <see cref="Priority.Order"/>).</summary>
    public int Order { get; set; } = order;
    /// <summary>Where the channel came from: config, followers or (later) drops discovery.</summary>
    public ChannelSource Source { get; set; } = ChannelSource.Config;

    public bool IsOnline { get; private set; }
    public DateTimeOffset OnlineAt { get; private set; }
    public DateTimeOffset OfflineAt { get; private set; }
    /// <summary>PubSub "stream-up" arrives before the API reports the stream; wait before checking.</summary>
    public DateTimeOffset StreamUpAt { get; set; }

    public int Points { get; set; }
    public double MultiplierFactor { get; set; }

    public string? BroadcastId { get; set; }
    public string? Title { get; set; }
    public GameInfo? Game { get; set; }
    public IReadOnlyList<string> CampaignIds { get; set; } = [];
    public DateTimeOffset StreamInfoAt { get; set; }

    public bool WatchStreakMissing { get; set; } = true;
    public double MinutesWatched { get; set; }
    public DateTimeOffset LastMinuteWatchedAt { get; set; }

    /// <summary>Points earned this session per reason (WATCH, CLAIM, WATCH_STREAK, RAID...).</summary>
    public ConcurrentDictionary<string, (int Count, int Amount)> History { get; } = new();

    /// <returns>True if the channel just went online.</returns>
    public bool SetOnline(DateTimeOffset? at = null)
    {
        if (IsOnline)
            return false;
        IsOnline = true;
        OnlineAt = at ?? DateTimeOffset.UtcNow;
        WatchStreakMissing = true;
        MinutesWatched = 0;
        LastMinuteWatchedAt = default;
        return true;
    }

    /// <returns>True if the channel just went offline.</returns>
    public bool SetOffline(DateTimeOffset? at = null)
    {
        if (!IsOnline)
            return false;
        IsOnline = false;
        OfflineAt = at ?? DateTimeOffset.UtcNow;
        BroadcastId = null;
        CampaignIds = [];
        return true;
    }

    public void AddHistory(string reason, int amount)
    {
        History.AddOrUpdate(reason, (1, amount), (_, old) => (old.Count + 1, old.Amount + amount));
        if (reason == "WATCH_STREAK")
            WatchStreakMissing = false;
    }

    public bool HasDrops => Settings.ClaimDrops == true && IsOnline && CampaignIds.Count > 0;

    public override string ToString() => $"{Login} ({Points:N0} pts)";
}

public enum ChannelSource { Config, Followers, Drops }

/// <summary>The set of mined channels. Channels can be added and removed while running.</summary>
public sealed class ChannelRegistry
{
    private readonly ConcurrentDictionary<string, Channel> _byId = new();

    public IReadOnlyCollection<Channel> All => _byId.Values.OrderBy(c => c.Order).ToList();

    public Channel? GetById(string? id) => id is not null && _byId.TryGetValue(id, out var c) ? c : null;

    public Channel? GetByLogin(string login) =>
        _byId.Values.FirstOrDefault(c => c.Login.Equals(login, StringComparison.OrdinalIgnoreCase));

    public bool TryAdd(Channel channel) => _byId.TryAdd(channel.Id, channel);

    public bool TryRemove(string id, out Channel? channel) => _byId.TryRemove(id, out channel);
}
