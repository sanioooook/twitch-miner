using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using TwitchMiner.Analytics;
using TwitchMiner.Config;
using TwitchMiner.Mining;
using TwitchMiner.Notifications;
using TwitchMiner.PubSub;
using TwitchMiner.Twitch;

namespace TwitchMiner.Predictions;

/// <summary>One side of a prediction, with the crowd numbers the strategies look at.</summary>
public sealed class Outcome
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Color { get; init; }
    public long TotalUsers { get; set; }
    public long TotalPoints { get; set; }
    /// <summary>Biggest single bet on this outcome.</summary>
    public long TopPoints { get; set; }
    public double PercentageUsers { get; set; }
    /// <summary>Payout ratio: all points / points on this outcome.</summary>
    public double Odds { get; set; }
    public double OddsPercentage { get; set; }

    public override string ToString() =>
        $"\"{Title}\" ({PercentageUsers:0.#}% of {TotalUsers:N0} users, odds {Odds:0.##})";
}

public sealed class PredictionEvent
{
    public required Channel Channel { get; init; }
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required List<Outcome> Outcomes { get; init; }
    public required BetSettings Settings { get; init; }
    public string Status { get; set; } = "ACTIVE";
    public Outcome? Choice { get; set; }
    public int Amount { get; set; }
    public bool Placed { get; set; }
    public bool Confirmed { get; set; }
}

/// <summary>
/// Bets channel points on predictions, the way the Python miner does: when a prediction opens on a channel
/// with <c>makePredictions</c>, wait until the configured moment (to see how the crowd votes), pick an outcome
/// by the strategy, bet a percentage of the balance, then log the result.
/// PubSub topics: <c>predictions-channel-v1.{channelId}</c> and <c>predictions-user-v1.{userId}</c>.
/// </summary>
public sealed class PredictionService(
    ChannelRegistry registry,
    TwitchApi api,
    AnalyticsStore analytics,
    AccountNotifier notifier,
    ILogger<PredictionService> logger)
{
    private readonly ConcurrentDictionary<string, PredictionEvent> _events = new();
    /// <summary>One bet decision at a time per channel: two predictions closing together must not both use the same daily limit.</summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _placing = new();
    /// <summary>Limits already reported, so a day or a pause sends one message.</summary>
    private readonly ConcurrentDictionary<string, bool> _limitsReported = new();

    public void OnChannelEvent(PubSubMessage message, CancellationToken ct)
    {
        var ev = message.Data?["event"];
        var id = ev?["id"]?.GetValue<string>();
        if (ev is null || id is null || registry.GetById(message.TopicId) is not { } channel)
            return;
        var status = ev["status"]?.GetValue<string>() ?? "";

        if (message.Type == "event-created" && status == "ACTIVE" && !_events.ContainsKey(id))
            OnCreated(channel, id, ev, ct);
        else if (message.Type == "event-updated" && _events.TryGetValue(id, out var known))
        {
            known.Status = status;
            if (!known.Placed)
                UpdateOutcomes(known.Outcomes, ev["outcomes"]);
        }
    }

    private void OnCreated(Channel channel, string id, JsonNode ev, CancellationToken ct)
    {
        if (channel.Settings.MakePredictions != true || channel.Settings.Bet is not { } settings || !channel.IsOnline)
            return;
        var title = ev["title"]?.GetValue<string>()?.Trim() ?? "?";
        if (channel.Points <= settings.MinimumPoints)
        {
            logger.LogInformation("🔮 {Channel}: prediction \"{Title}\", not betting: balance is at or below the minimum {Minimum:N0}",
                channel, title, settings.MinimumPoints);
            return;
        }

        var window = ev["prediction_window_seconds"]?.GetValue<double>() ?? 0;
        var createdAt = DateTimeOffset.TryParse(ev["created_at"]?.GetValue<string>(), out var c) ? c : DateTimeOffset.UtcNow;
        var wait = BetWait(createdAt, DateTimeOffset.UtcNow, window, settings);
        if (wait <= TimeSpan.Zero)
            return;

        var outcomes = new List<Outcome>();
        if (ev["outcomes"] is JsonArray list)
            foreach (var o in list)
                if (o?["id"]?.GetValue<string>() is { } oid)
                    outcomes.Add(new Outcome
                    {
                        Id = oid,
                        Title = o["title"]?.GetValue<string>()?.Trim() ?? "?",
                        Color = o["color"]?.GetValue<string>() ?? "",
                    });
        UpdateOutcomes(outcomes, ev["outcomes"]);

        var prediction = new PredictionEvent { Channel = channel, Id = id, Title = title, Outcomes = outcomes, Settings = settings };
        _events[id] = prediction;
        logger.LogInformation("🔮 {Channel}: prediction \"{Title}\" ({Outcomes}), betting in {Seconds:0}s",
            channel, title, string.Join(" / ", outcomes.Select(o => o.Title)), wait.TotalSeconds);

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(wait, ct);
                var gate = _placing.GetOrAdd(channel.Id, _ => new SemaphoreSlim(1, 1));
                await gate.WaitAsync(ct);
                try { await PlaceAsync(prediction, ct); }
                finally { gate.Release(); }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                logger.LogError(ex, "Bet on {Channel} failed", channel);
            }
        }, ct);
    }

    private async Task PlaceAsync(PredictionEvent prediction, CancellationToken ct)
    {
        var channel = prediction.Channel;
        if (prediction.Status != "ACTIVE")
        {
            logger.LogInformation("🔮 {Channel}: prediction \"{Title}\" is {Status} already, no bet", channel, prediction.Title,
                prediction.Status.ToLowerInvariant());
            return;
        }

        var settings = prediction.Settings;
        var choice = Decide(prediction.Outcomes, settings);
        if (choice is null)
            return;

        if (settings.Filter is { } filter && !FilterPasses(filter, choice, prediction.Outcomes, out var value))
        {
            logger.LogInformation("🔮 {Channel}: skipped \"{Title}\": filter {By} {Where} {Limit} not met (it is {Value:0.##})",
                channel, prediction.Title, filter.By, filter.Where, filter.Value, value);
            return;
        }

        var amount = BetAmount(channel.Points, settings, choice, stealthMargin: Random.Shared.Next(1, 6));
        var limits = Limits(channel, settings, DateTimeOffset.Now);
        if (limits.PausedUntil is { } until)
        {
            logger.LogInformation("🔮 {Channel}: skipped \"{Title}\": {Losses} bets lost in a row, no bets until {Until:yyyy-MM-dd HH:mm}",
                channel, prediction.Title, settings.PauseAfterLosses, until);
            ReportLimit(channel, $"pause {until:O}", "n.betPaused",
                ("losses", $"{settings.PauseAfterLosses}"), ("time", $"{until:yyyy-MM-dd HH:mm}"));
            return;
        }
        if (limits.Allowance is { } allowance && amount > allowance)
        {
            if (allowance < MinimumBet)
            {
                logger.LogInformation("🔮 {Channel}: skipped \"{Title}\": the daily loss limit of {Limit:N0} points is used up",
                    channel, prediction.Title, settings.DailyLossLimit);
                ReportLimit(channel, $"day {DateTimeOffset.Now:yyyy-MM-dd}", "n.betLimit", ("limit", $"{settings.DailyLossLimit:N0}"));
                return;
            }
            logger.LogInformation("🔮 {Channel}: bet lowered from {Amount:N0} to {Allowance:N0} by the daily loss limit", channel, amount, allowance);
            amount = (int)allowance;
        }
        if (amount < MinimumBet)
        {
            logger.LogInformation("🔮 {Channel}: skipped \"{Title}\": the bet would be {Amount} points, Twitch needs at least 10",
                channel, prediction.Title, amount);
            return;
        }

        prediction.Choice = choice;
        prediction.Amount = amount;
        prediction.Placed = true;
        var error = await api.MakePredictionAsync(prediction.Id, choice.Id, amount,
            Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)), ct);
        if (error is not null)
        {
            // Not staked: must not count against the limits. No answer at all may still mean a placed bet, but then
            // prediction-made arrives and sets it again
            if (!prediction.Confirmed)
                prediction.Placed = false;
            logger.LogWarning("Bet on {Channel} failed: {Error}", channel, error);
            return;
        }
        logger.LogInformation("🍀 {Channel}: bet {Amount:N0} on {Outcome} in \"{Title}\"", channel, amount, choice, prediction.Title);
    }

    private BetLimits Limits(Channel channel, BetSettings settings, DateTimeOffset now)
    {
        if (settings.DailyLossLimit is not > 0 && settings.PauseAfterLosses is not > 0)
            return new BetLimits(null, null);
        var placed = _events.Values.Where(e => e.Placed && e.Channel.Id == channel.Id).ToDictionary(e => e.Id, e => e.Amount);
        return BetHistory.Limits(analytics.ReadBets(channel.Login), placed, settings, now);
    }

    private void ReportLimit(Channel channel, string once, string key, params (string, string)[] vars)
    {
        if (_limitsReported.TryAdd($"{channel.Login} {once}", true))
            notifier.Send(NotificationEvent.BetLimit, channel.Login, key, [("channel", channel.Login), .. vars]);
    }

    public void OnUserEvent(PubSubMessage message)
    {
        var data = message.Data?["prediction"];
        var eventId = data?["event_id"]?.GetValue<string>();
        if (eventId is null || !_events.TryGetValue(eventId, out var prediction))
            return;
        var channel = prediction.Channel;

        if (message.Type == "prediction-made")
        {
            if (prediction.Confirmed || prediction.Choice is null) // null: you bet by hand before the miner did
                return;
            prediction.Confirmed = true;
            prediction.Placed = true;
            analytics.AnnotateBet(channel, "PREDICTION_MADE", $"{prediction.Amount:N0} on \"{prediction.Choice?.Title}\": {prediction.Title}",
                prediction.Id, prediction.Amount, prediction.Settings.Strategy);
            notifier.Send(NotificationEvent.BetPlaced, channel.Login, "n.betPlaced", BetVars(prediction, prediction.Amount), prediction.Title);
        }
        else if (message.Type == "prediction-result" && prediction.Confirmed)
        {
            _events.TryRemove(eventId, out _);
            var type = data?["result"]?["type"]?.GetValue<string>() ?? "?";
            var won = data?["result"]?["points_won"]?.GetValue<int?>() ?? 0;
            var gained = type == "REFUND" ? 0 : won - prediction.Amount;
            channel.AddHistory("PREDICTION", gained);
            analytics.AnnotateBet(channel, type, $"{(gained >= 0 ? "+" : "")}{gained:N0}: {prediction.Title}",
                prediction.Id, gained, prediction.Settings.Strategy);
            notifier.Send(NotificationEvent.BetResult, channel.Login,
                type switch { "WIN" => "n.betWon", "LOSE" => "n.betLost", _ => "n.betRefunded" },
                BetVars(prediction, Math.Abs(type == "REFUND" ? prediction.Amount : gained)), prediction.Title);

            switch (type)
            {
                case "WIN":
                    logger.LogInformation("🏆 {Channel}: won {Gained:N0} on {Outcome} in \"{Title}\"", channel, gained, prediction.Choice?.Title, prediction.Title);
                    break;
                case "LOSE":
                    logger.LogInformation("💸 {Channel}: lost {Amount:N0} on {Outcome} in \"{Title}\"", channel, prediction.Amount, prediction.Choice?.Title, prediction.Title);
                    break;
                default:
                    logger.LogInformation("🔮 {Channel}: \"{Title}\" was refunded", channel, prediction.Title);
                    break;
            }
        }
    }

    private static (string, string)[] BetVars(PredictionEvent prediction, int points) =>
        [("channel", prediction.Channel.Login), ("points", $"{points:N0}"), ("outcome", prediction.Choice?.Title ?? "?")];

    /// <summary>Twitch rejects smaller bets.</summary>
    internal const int MinimumBet = 10;

    /// <summary>Seconds after the prediction opens at which to bet.</summary>
    internal static double BetDelaySeconds(double window, BetSettings settings)
    {
        var delay = settings.Delay ?? 6;
        return settings.DelayMode switch
        {
            BetDelayMode.FromStart => Math.Min(delay, window),
            BetDelayMode.Percentage => window * delay,
            _ => Math.Max(window - delay, 0),
        };
    }

    /// <summary>How long to wait before betting. Never longer than the delay itself: if the computer's clock is slow,
    /// the prediction seems to open in the future and the bet would come too late.</summary>
    internal static TimeSpan BetWait(DateTimeOffset createdAt, DateTimeOffset now, double window, BetSettings settings)
    {
        var delay = TimeSpan.FromSeconds(BetDelaySeconds(window, settings));
        var wait = createdAt + delay - now;
        return wait < delay ? wait : delay;
    }

    /// <summary>Percentage of the balance, capped by MaxPoints; in stealth mode kept under the biggest bettor
    /// of that outcome by <paramref name="stealthMargin"/> points.</summary>
    internal static int BetAmount(int balance, BetSettings settings, Outcome choice, int stealthMargin)
    {
        var amount = (int)Math.Min(balance * (settings.Percentage ?? 5) / 100.0, settings.MaxPoints ?? 50_000);
        if (settings.StealthMode == true && amount >= choice.TopPoints && choice.TopPoints > 0)
            amount = (int)(choice.TopPoints - stealthMargin);
        return amount;
    }

    /// <summary>Copies the crowd numbers from a PubSub event and recomputes the derived values.</summary>
    internal static void UpdateOutcomes(List<Outcome> outcomes, JsonNode? source)
    {
        if (source is not JsonArray list)
            return;
        foreach (var o in list)
        {
            var target = outcomes.FirstOrDefault(x => x.Id == o?["id"]?.GetValue<string>());
            if (target is null || o is null)
                continue;
            target.TotalUsers = o["total_users"]?.GetValue<long>() ?? 0;
            target.TotalPoints = o["total_points"]?.GetValue<long>() ?? 0;
            target.TopPoints = o["top_predictors"] is JsonArray top && top.Count > 0
                ? top.Max(p => p?["points"]?.GetValue<long>() ?? 0)
                : 0;
        }
        var users = outcomes.Sum(o => o.TotalUsers);
        var points = outcomes.Sum(o => o.TotalPoints);
        foreach (var o in outcomes)
        {
            o.PercentageUsers = users > 0 ? 100.0 * o.TotalUsers / users : 0;
            o.Odds = o.TotalPoints > 0 ? (double)points / o.TotalPoints : 0;
            o.OddsPercentage = o.Odds > 0 ? 100 / o.Odds : 0;
        }
    }

    public static Outcome? Decide(List<Outcome> outcomes, BetSettings settings)
    {
        if (outcomes.Count == 0)
            return null;
        Outcome Max(Func<Outcome, double> key) => outcomes.MaxBy(key)!;
        Outcome Nth(int n) => outcomes.Count > n ? outcomes[n] : outcomes[0];
        return settings.Strategy switch
        {
            BetStrategy.MostVoted => Max(o => o.TotalUsers),
            BetStrategy.HighOdds => Max(o => o.Odds),
            BetStrategy.Percentage => Max(o => o.OddsPercentage),
            BetStrategy.SmartMoney => Max(o => o.TopPoints),
            BetStrategy.Number1 => Nth(0),
            BetStrategy.Number2 => Nth(1),
            BetStrategy.Number3 => Nth(2),
            BetStrategy.Number4 => Nth(3),
            BetStrategy.Number5 => Nth(4),
            BetStrategy.Number6 => Nth(5),
            BetStrategy.Number7 => Nth(6),
            BetStrategy.Number8 => Nth(7),
            _ => outcomes.Count >= 2 && Math.Abs(outcomes[0].PercentageUsers - outcomes[1].PercentageUsers) < (settings.PercentageGap ?? 20)
                ? Max(o => o.Odds)
                : Max(o => o.TotalUsers),
        };
    }

    internal static bool FilterPasses(BetFilter filter, Outcome choice, List<Outcome> outcomes, out double value)
    {
        value = filter.By switch
        {
            BetFilterKey.TotalUsers => outcomes.Sum(o => o.TotalUsers),
            BetFilterKey.TotalPoints => outcomes.Sum(o => o.TotalPoints),
            BetFilterKey.PercentageUsers => choice.PercentageUsers,
            BetFilterKey.OddsPercentage => choice.OddsPercentage,
            BetFilterKey.Odds => choice.Odds,
            BetFilterKey.TopPoints => choice.TopPoints,
            BetFilterKey.DecisionUsers => choice.TotalUsers,
            BetFilterKey.DecisionPoints => choice.TotalPoints,
            _ => 0,
        };
        return filter.Where switch
        {
            BetCondition.Gt => value > filter.Value,
            BetCondition.Lt => value < filter.Value,
            BetCondition.Gte => value >= filter.Value,
            _ => value <= filter.Value,
        };
    }
}
