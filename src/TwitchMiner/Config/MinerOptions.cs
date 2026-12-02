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

    /// <summary>Drops by category: games to farm, the miner finds channels itself.</summary>
    public DropsOptions Drops { get; set; } = new();
}

public sealed class DropsOptions
{
    /// <summary>Games to farm drops for, in priority order (name as on Twitch, e.g. "Zenless Zone Zero").
    /// Empty = no hunting: drops only progress on channels you mine anyway.</summary>
    public List<string> Games { get; set; } = [];

    /// <summary>Skip campaigns whose game account isn't linked to Twitch (their drops can't be claimed).</summary>
    public bool RequireLinkedAccount { get; set; } = true;

    /// <summary>How many live channels of a game to look at when picking one.</summary>
    public int DirectoryLimit { get; set; } = 30;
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
