using System.Text.Json.Nodes;
using TwitchMiner.Config;
using TwitchMiner.Predictions;

namespace TwitchMiner.Tests;

public class PredictionTests
{
    private static Outcome O(string id, long users = 0, long points = 0, long top = 0) =>
        new() { Id = id, Title = id, Color = "", TotalUsers = users, TotalPoints = points, TopPoints = top };

    /// <summary>Two outcomes with the derived numbers computed the way the PubSub update does it.</summary>
    private static List<Outcome> Pair(long usersA, long pointsA, long usersB, long pointsB, long topA = 0, long topB = 0)
    {
        var outcomes = new List<Outcome> { O("a"), O("b") };
        PredictionService.UpdateOutcomes(outcomes, JsonNode.Parse($$"""
            [ { "id": "a", "total_users": {{usersA}}, "total_points": {{pointsA}}, "top_predictors": [ { "points": {{topA}} } ] },
              { "id": "b", "total_users": {{usersB}}, "total_points": {{pointsB}}, "top_predictors": [ { "points": {{topB}} } ] } ]
            """));
        return outcomes;
    }

    private static BetSettings Bet(BetStrategy strategy, int gap = 20) =>
        new BetSettings { Strategy = strategy, PercentageGap = gap }.MergeOver(new BetSettings());

    [Fact]
    public void Outcome_numbers_are_computed_from_the_crowd()
    {
        var o = Pair(usersA: 75, pointsA: 1000, usersB: 25, pointsB: 3000, topA: 400, topB: 50);
        Assert.Equal(75, o[0].PercentageUsers, 3);
        Assert.Equal(25, o[1].PercentageUsers, 3);
        Assert.Equal(4.0, o[0].Odds, 3);          // 4000 / 1000
        Assert.Equal(4.0 / 3, o[1].Odds, 3);      // 4000 / 3000
        Assert.Equal(25, o[0].OddsPercentage, 3); // 100 / odds
        Assert.Equal(400, o[0].TopPoints);
    }

    [Fact]
    public void Outcomes_without_points_have_no_odds_instead_of_dividing_by_zero()
    {
        var o = Pair(0, 0, 0, 0);
        Assert.All(o, x => { Assert.Equal(0, x.Odds); Assert.Equal(0, x.PercentageUsers); Assert.Equal(0, x.OddsPercentage); });
    }

    [Fact]
    public void Update_ignores_unknown_outcomes_and_non_lists()
    {
        var o = new List<Outcome> { O("a", users: 5) };
        PredictionService.UpdateOutcomes(o, JsonNode.Parse("""[ { "id": "zzz", "total_users": 99 } ]"""));
        PredictionService.UpdateOutcomes(o, JsonNode.Parse("""{ "not": "a list" }"""));
        Assert.Equal(5, o[0].TotalUsers);
    }

    [Theory]
    [InlineData(BetStrategy.MostVoted, "a")]  // 75% of users
    [InlineData(BetStrategy.HighOdds, "a")]   // fewer points on a → higher odds
    [InlineData(BetStrategy.Percentage, "b")] // higher odds percentage = lower odds
    [InlineData(BetStrategy.SmartMoney, "a")] // biggest single bet is on a
    [InlineData(BetStrategy.Number1, "a")]
    [InlineData(BetStrategy.Number2, "b")]
    public void Strategies_pick_the_expected_outcome(BetStrategy strategy, string expected)
    {
        var o = Pair(usersA: 75, pointsA: 1000, usersB: 25, pointsB: 3000, topA: 400, topB: 50);
        Assert.Equal(expected, PredictionService.Decide(o, Bet(strategy))!.Id);
    }

    [Fact]
    public void Number_strategy_beyond_the_outcomes_falls_back_to_the_first()
    {
        var o = Pair(1, 1, 1, 1);
        Assert.Equal("a", PredictionService.Decide(o, Bet(BetStrategy.Number5))!.Id);
    }

    [Fact]
    public void Smart_follows_the_crowd_when_the_vote_is_clear()
    {
        // 80% vs 20%: gap 60 >= 20 → most voted (a), although b pays more
        var o = Pair(usersA: 80, pointsA: 8000, usersB: 20, pointsB: 1000);
        Assert.Equal("a", PredictionService.Decide(o, Bet(BetStrategy.Smart))!.Id);
    }

    [Fact]
    public void Smart_takes_the_higher_odds_when_the_vote_is_close()
    {
        // 55% vs 45%: gap 10 < 20 → higher odds (b has fewer points on it)
        var o = Pair(usersA: 55, pointsA: 8000, usersB: 45, pointsB: 1000);
        Assert.Equal("b", PredictionService.Decide(o, Bet(BetStrategy.Smart))!.Id);
        // With a smaller gap setting the same vote counts as clear
        Assert.Equal("a", PredictionService.Decide(o, Bet(BetStrategy.Smart, gap: 5))!.Id);
    }

    [Fact]
    public void No_outcomes_no_decision() =>
        Assert.Null(PredictionService.Decide([], Bet(BetStrategy.MostVoted)));

    [Theory]
    [InlineData(BetCondition.Gt, 50, true)]
    [InlineData(BetCondition.Gt, 75, false)]
    [InlineData(BetCondition.Gte, 75, true)]
    [InlineData(BetCondition.Lt, 80, true)]
    [InlineData(BetCondition.Lte, 75, true)]
    [InlineData(BetCondition.Lte, 74, false)]
    public void Filter_compares_the_chosen_outcome(BetCondition where, double limit, bool passes)
    {
        var o = Pair(usersA: 75, pointsA: 1000, usersB: 25, pointsB: 3000);
        var filter = new BetFilter { By = BetFilterKey.PercentageUsers, Where = where, Value = limit };
        Assert.Equal(passes, PredictionService.FilterPasses(filter, o[0], o, out var value));
        Assert.Equal(75, value, 3);
    }

    [Theory]
    [InlineData(BetFilterKey.TotalUsers, 100)]
    [InlineData(BetFilterKey.TotalPoints, 4000)]
    [InlineData(BetFilterKey.DecisionUsers, 75)]
    [InlineData(BetFilterKey.DecisionPoints, 1000)]
    [InlineData(BetFilterKey.TopPoints, 400)]
    [InlineData(BetFilterKey.Odds, 4)]
    public void Filter_reads_the_right_number(BetFilterKey by, double expected)
    {
        var o = Pair(usersA: 75, pointsA: 1000, usersB: 25, pointsB: 3000, topA: 400);
        PredictionService.FilterPasses(new BetFilter { By = by, Where = BetCondition.Gte, Value = 0 }, o[0], o, out var value);
        Assert.Equal(expected, value, 3);
    }

    [Theory]
    [InlineData(100_000, 5, 50_000, 5_000)]   // 5% of 100k
    [InlineData(10_000_000, 5, 50_000, 50_000)] // capped by maxPoints
    [InlineData(150, 5, 50_000, 7)]            // under Twitch's minimum (the caller skips it)
    public void Amount_is_a_percentage_of_the_balance_with_a_cap(int balance, int percent, int max, int expected)
    {
        var settings = new BetSettings { Percentage = percent, MaxPoints = max }.MergeOver(new BetSettings());
        Assert.Equal(expected, PredictionService.BetAmount(balance, settings, O("a", top: 0), stealthMargin: 3));
    }

    [Fact]
    public void Stealth_mode_stays_under_the_biggest_bettor()
    {
        var settings = new BetSettings { Percentage = 10, StealthMode = true }.MergeOver(new BetSettings());
        Assert.Equal(997, PredictionService.BetAmount(100_000, settings, O("a", top: 1000), stealthMargin: 3));
        // A bet already smaller than the top bettor's is left alone
        Assert.Equal(1000, PredictionService.BetAmount(10_000, settings, O("a", top: 5000), stealthMargin: 3));
    }

    [Fact]
    public void Minimum_bet_is_twitchs_limit() => Assert.Equal(10, PredictionService.MinimumBet);

    [Theory]
    [InlineData(BetDelayMode.FromEnd, 6, 120, 114)]
    [InlineData(BetDelayMode.FromEnd, 200, 120, 0)]     // never before the start
    [InlineData(BetDelayMode.FromStart, 10, 120, 10)]
    [InlineData(BetDelayMode.FromStart, 500, 120, 120)] // never after the end
    [InlineData(BetDelayMode.Percentage, 0.4, 300, 120)]
    public void Bet_time_follows_the_delay_mode(BetDelayMode mode, double delay, double window, double expected)
    {
        var settings = new BetSettings { DelayMode = mode, Delay = delay }.MergeOver(new BetSettings());
        Assert.Equal(expected, PredictionService.BetDelaySeconds(window, settings), 3);
    }

    [Theory]
    [InlineData(1, 99)] // opened a second ago
    [InlineData(0, 100)]
    [InlineData(-6.6, 100)] // the computer's clock is 6.6 s slow
    [InlineData(130, -30)] // too late to bet
    public void A_slow_clock_does_not_delay_the_bet(double secondsSinceCreated, double expected)
    {
        var createdAt = new DateTimeOffset(2026, 12, 23, 0, 0, 0, TimeSpan.Zero);
        var settings = new BetSettings { DelayMode = BetDelayMode.FromEnd, Delay = 20 };

        var wait = PredictionService.BetWait(createdAt, createdAt.AddSeconds(secondsSinceCreated), 120, settings);

        Assert.Equal(expected, wait.TotalSeconds, 3);
    }
}
