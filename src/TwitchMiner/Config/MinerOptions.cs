namespace TwitchMiner.Config;

/// <summary>Root of config.json.</summary>
public sealed class MinerOptions
{
    /// <summary>Folder for auth token and other state (relative to the working directory).</summary>
    public string DataDir { get; set; } = "data";

    /// <summary>Channels to mine, in priority order.</summary>
    public List<ChannelOptions> Channels { get; set; } = [];

    /// <summary>Also mine every channel the account follows (added after <see cref="Channels"/>).</summary>
    public bool Followers { get; set; }

    /// <summary>Logins never mined, even when followed.</summary>
    public List<string> Blacklist { get; set; } = [];

    /// <summary>Order in which the two watch slots are filled. Empty = Streak, Drops, Order.
    /// (No initializer: the config binder would append to it instead of replacing.)</summary>
    public List<Priority> Priority { get; set; } = [];

    /// <summary>Defaults for every channel; per-channel values override them.</summary>
    public ChannelSettings Defaults { get; set; } = new();

    /// <summary>Re-read config.json every N seconds and add/remove channels without a restart. 0 = off.</summary>
    public int ReloadSeconds { get; set; } = 60;
}

public sealed class ChannelOptions
{
    public string Login { get; set; } = "";
    public ChannelSettings? Settings { get; set; }
}

/// <summary>All nullable so a channel can override only what it sets.</summary>
public sealed class ChannelSettings
{
    public bool? ClaimBonus { get; set; }
    public bool? ClaimMoments { get; set; }
    public bool? FollowRaids { get; set; }
    public bool? WatchStreak { get; set; }
    public bool? ClaimDrops { get; set; }

    public ChannelSettings MergeOver(ChannelSettings defaults) => new()
    {
        ClaimBonus = ClaimBonus ?? defaults.ClaimBonus ?? true,
        ClaimMoments = ClaimMoments ?? defaults.ClaimMoments ?? true,
        FollowRaids = FollowRaids ?? defaults.FollowRaids ?? true,
        WatchStreak = WatchStreak ?? defaults.WatchStreak ?? true,
        ClaimDrops = ClaimDrops ?? defaults.ClaimDrops ?? true,
    };
}

public enum Priority
{
    /// <summary>Channels in the order they are listed.</summary>
    Order,
    /// <summary>Channels where the watch streak bonus is still missing this stream.</summary>
    Streak,
    /// <summary>Channels with an active, progressable drops campaign.</summary>
    Drops,
    /// <summary>Channels where the account has a points multiplier (subscribed).</summary>
    Subscribed,
    PointsAscending,
    PointsDescending,
}
