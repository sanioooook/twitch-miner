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

    /// <summary>Local web page with points charts and the miner's state.</summary>
    public DashboardOptions Dashboard { get; set; } = new();

    /// <summary>More Twitch accounts mined by this process, each with its own config file
    /// (channels, drops, defaults...). Only read from the main config.json.</summary>
    public List<AccountOptions> Accounts { get; set; } = [];

    /// <summary>Look for a newer release on GitHub every 6 hours and say so in the console and on the dashboard.</summary>
    public bool CheckUpdates { get; set; } = true;

    /// <summary>Messages to Telegram, Discord or a webhook. Only read from the main config.json; covers every account.</summary>
    public NotificationOptions Notifications { get; set; } = new();
}

public sealed class NotificationOptions
{
    /// <summary>Language of the messages: a dashboard language code (en, uk, ru, de...).</summary>
    public string Language { get; set; } = "en";
    public NotificationEvents Events { get; set; } = new();
    public TelegramOptions Telegram { get; set; } = new();
    public DiscordOptions Discord { get; set; } = new();
    public WebhookOptions Webhook { get; set; } = new();
}

/// <summary>What to send a message about.</summary>
public sealed class NotificationEvents
{
    public bool DropClaimed { get; set; } = true;
    /// <summary>A bet was won, lost or refunded.</summary>
    public bool BetResult { get; set; } = true;
    public bool BetPlaced { get; set; }
    /// <summary>Betting stopped by <see cref="BetSettings.DailyLossLimit"/> or <see cref="BetSettings.PauseAfterLosses"/>.</summary>
    public bool BetLimit { get; set; } = true;
    public bool StreamOnline { get; set; }
    /// <summary>Someone wrote your name in a chat the miner sits in.</summary>
    public bool ChatMention { get; set; }
    public bool LoginNeeded { get; set; } = true;
    public bool UpdateAvailable { get; set; } = true;
}

public sealed class TelegramOptions
{
    /// <summary>Token of your own bot, from @BotFather. Telegram is off while the token or the chat is empty.</summary>
    public string Token { get; set; } = "";
    /// <summary>Your chat with the bot (a number), or a group or @channel the bot may write to.</summary>
    public string ChatId { get; set; } = "";
}

public sealed class DiscordOptions
{
    /// <summary>Webhook URL of a Discord channel (channel settings, Integrations, Webhooks).</summary>
    public string WebhookUrl { get; set; } = "";
}

public sealed class WebhookOptions
{
    /// <summary>Any URL that takes a POST with JSON, e.g. a Home Assistant webhook.</summary>
    public string Url { get; set; } = "";
}

public sealed class AccountOptions
{
    /// <summary>Short name: the folder under accounts/ and the key on the dashboard.</summary>
    public string Name { get; set; } = "";
    /// <summary>Its config file, relative to the main config.json. Empty = accounts/{name}/config.json.</summary>
    public string Config { get; set; } = "";
    public bool Enabled { get; set; } = true;
}

public sealed class DashboardOptions
{
    public bool Enabled { get; set; } = true;
    /// <summary>"localhost" = this PC only; "+" = every interface (needed in Docker).</summary>
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 5012;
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
    /// <summary>False = keep it in the list (and on the dashboard) but don't mine it at all.</summary>
    public bool Enabled { get; set; } = true;
    public ChannelSettings? Settings { get; set; }
}

/// <summary>All nullable so a channel can override only what it sets.</summary>
public sealed class ChannelSettings
{
    /// <summary>Take a watch slot (points for watching, streak, drops progress). False = only the
    /// PubSub features: bonus chests, raids, moments, predictions, chat.</summary>
    public bool? Watch { get; set; }
    public bool? ClaimBonus { get; set; }
    public bool? ClaimMoments { get; set; }
    public bool? FollowRaids { get; set; }
    public bool? WatchStreak { get; set; }
    public bool? ClaimDrops { get; set; }
    /// <summary>Bet channel points on predictions (see <see cref="Bet"/>). Off by default.</summary>
    public bool? MakePredictions { get; set; }
    /// <summary>When to sit in the channel's IRC chat.</summary>
    public ChatPresence? Chat { get; set; }
    public BetSettings? Bet { get; set; }

    public ChannelSettings MergeOver(ChannelSettings defaults) => new()
    {
        Watch = Watch ?? defaults.Watch ?? true,
        ClaimBonus = ClaimBonus ?? defaults.ClaimBonus ?? true,
        ClaimMoments = ClaimMoments ?? defaults.ClaimMoments ?? true,
        FollowRaids = FollowRaids ?? defaults.FollowRaids ?? true,
        WatchStreak = WatchStreak ?? defaults.WatchStreak ?? true,
        ClaimDrops = ClaimDrops ?? defaults.ClaimDrops ?? true,
        MakePredictions = MakePredictions ?? defaults.MakePredictions ?? false,
        Chat = Chat ?? defaults.Chat ?? ChatPresence.Online,
        Bet = (Bet ?? new()).MergeOver(defaults.Bet ?? new()),
    };
}

public enum ChatPresence { Always, Online, Offline, Never }

/// <summary>How to bet on a prediction. Same knobs as the Python miner.</summary>
public sealed class BetSettings
{
    public BetStrategy? Strategy { get; set; }
    /// <summary>Percent of the channel balance to bet.</summary>
    public int? Percentage { get; set; }
    /// <summary>Smart strategy: below this gap (in % of voters) between two outcomes, go for the higher odds.</summary>
    public int? PercentageGap { get; set; }
    public int? MaxPoints { get; set; }
    /// <summary>Don't bet while the balance is at or below this.</summary>
    public int? MinimumPoints { get; set; }
    /// <summary>Never bet more than the biggest bettor on that outcome (minus 1-5 points).</summary>
    public bool? StealthMode { get; set; }
    /// <summary>When to bet: see <see cref="DelayMode"/>. Later = more data about how others voted.</summary>
    public double? Delay { get; set; }
    public BetDelayMode? DelayMode { get; set; }
    /// <summary>Skip the bet unless this holds, e.g. { "by": "PercentageUsers", "where": "Gte", "value": 20 }.</summary>
    public BetFilter? Filter { get; set; }
    /// <summary>The most points a day (local time) may cost on this channel, open bets included; the last bet is
    /// made smaller to fit. 0 = no limit.</summary>
    public int? DailyLossLimit { get; set; }
    /// <summary>After this many lost bets in a row, stop betting on the channel for <see cref="PauseHours"/>. 0 = never.</summary>
    public int? PauseAfterLosses { get; set; }
    public int? PauseHours { get; set; }

    public BetSettings MergeOver(BetSettings defaults) => new()
    {
        Strategy = Strategy ?? defaults.Strategy ?? BetStrategy.Smart,
        Percentage = Percentage ?? defaults.Percentage ?? 5,
        PercentageGap = PercentageGap ?? defaults.PercentageGap ?? 20,
        MaxPoints = MaxPoints ?? defaults.MaxPoints ?? 50_000,
        MinimumPoints = MinimumPoints ?? defaults.MinimumPoints ?? 0,
        StealthMode = StealthMode ?? defaults.StealthMode ?? false,
        Delay = Delay ?? defaults.Delay ?? 6,
        DelayMode = DelayMode ?? defaults.DelayMode ?? BetDelayMode.FromEnd,
        Filter = Filter ?? defaults.Filter,
        DailyLossLimit = DailyLossLimit ?? defaults.DailyLossLimit ?? 0,
        PauseAfterLosses = PauseAfterLosses ?? defaults.PauseAfterLosses ?? 0,
        PauseHours = PauseHours ?? defaults.PauseHours ?? 12,
    };
}

public enum BetStrategy
{
    /// <summary>The outcome most users voted for.</summary>
    MostVoted,
    /// <summary>The outcome with the highest odds (fewest points on it).</summary>
    HighOdds,
    /// <summary>The outcome with the highest odds percentage.</summary>
    Percentage,
    /// <summary>The outcome the single biggest bettor chose.</summary>
    SmartMoney,
    /// <summary>MostVoted, unless the vote is close (see PercentageGap): then HighOdds.</summary>
    Smart,
    Number1, Number2, Number3, Number4, Number5, Number6, Number7, Number8,
}

public enum BetDelayMode
{
    /// <summary>Bet Delay seconds after the prediction opens.</summary>
    FromStart,
    /// <summary>Bet Delay seconds before it closes.</summary>
    FromEnd,
    /// <summary>Bet when Delay (0..1) of the window has passed, e.g. 0.4.</summary>
    Percentage,
}

public sealed class BetFilter
{
    public BetFilterKey By { get; set; }
    public BetCondition Where { get; set; }
    public double Value { get; set; }
}

public enum BetFilterKey { PercentageUsers, OddsPercentage, Odds, TopPoints, TotalUsers, TotalPoints, DecisionUsers, DecisionPoints }

public enum BetCondition { Gt, Lt, Gte, Lte }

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
