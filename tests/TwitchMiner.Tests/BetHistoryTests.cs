using Microsoft.Extensions.Logging.Abstractions;
using TwitchMiner.Analytics;
using TwitchMiner.Config;
using TwitchMiner.Predictions;
using TwitchMiner.Twitch;

namespace TwitchMiner.Tests;

public class BetHistoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 15, 0, 0, TimeSpan.FromHours(2));
    private static readonly Dictionary<string, int> None = [];

    private static BetRecord At(double hoursAgo, string type, int points, string? id = null) =>
        new(Now.AddHours(-hoursAgo).ToUnixTimeMilliseconds(), type, points, id, "Smart");

    private static BetSettings Settings(int limit = 0, int losses = 0, int hours = 12) =>
        new() { DailyLossLimit = limit, PauseAfterLosses = losses, PauseHours = hours };

    [Fact]
    public void Totals_count_results_not_bets()
    {
        BetRecord[] bets = [At(5, "PREDICTION_MADE", 100), At(4, "WIN", 150), At(3, "LOSE", -100), At(2, "REFUND", 0), At(1, "LOSE", -70)];
        Assert.Equal(new BetTotals(1, 2, 1, -20), BetHistory.Totals(bets));
    }

    [Fact]
    public void No_limits_unless_set()
    {
        var limits = BetHistory.Limits([At(1, "LOSE", -1_000_000)], None, Settings(), Now);
        Assert.Null(limits.Allowance);
        Assert.Null(limits.PausedUntil);
    }

    [Fact]
    public void Daily_limit_shrinks_with_losses_and_grows_back_with_wins()
    {
        Assert.Equal(1000, BetHistory.Limits([], None, Settings(limit: 1000), Now).Allowance);
        Assert.Equal(400, BetHistory.Limits([At(1, "LOSE", -600)], None, Settings(limit: 1000), Now).Allowance);
        Assert.Equal(700, BetHistory.Limits([At(2, "LOSE", -600), At(1, "WIN", 300)], None, Settings(limit: 1000), Now).Allowance);
        Assert.Equal(0, BetHistory.Limits([At(1, "LOSE", -5000)], None, Settings(limit: 1000), Now).Allowance);
    }

    [Fact]
    public void Daily_limit_starts_again_at_local_midnight() // 15 h ago
    {
        Assert.Equal(1000, BetHistory.Limits([At(15.1, "LOSE", -600)], None, Settings(limit: 1000), Now).Allowance);
        Assert.Equal(400, BetHistory.Limits([At(14.9, "LOSE", -600)], None, Settings(limit: 1000), Now).Allowance);
    }

    [Fact]
    public void Open_bets_count_as_lost_until_their_result()
    {
        var open = At(1, "PREDICTION_MADE", 300, "a");
        Assert.Equal(700, BetHistory.Limits([open], None, Settings(limit: 1000), Now).Allowance);
        // The same bet known from memory isn't counted twice, another one is added
        Assert.Equal(500, BetHistory.Limits([open], new Dictionary<string, int> { ["a"] = 300, ["b"] = 200 }, Settings(limit: 1000), Now).Allowance);
        Assert.Equal(1000, BetHistory.Limits([open, At(0.5, "REFUND", 0, "a")], None, Settings(limit: 1000), Now).Allowance);
        // No result for a day: it was missed while the miner was off
        Assert.Equal(1000, BetHistory.Limits([At(25, "PREDICTION_MADE", 300, "a")], None, Settings(limit: 1000), Now).Allowance);
    }

    [Fact]
    public void Losses_in_a_row_pause_the_channel()
    {
        BetRecord[] three = [At(5, "LOSE", -1), At(4, "REFUND", 0), At(3, "LOSE", -1), At(2, "LOSE", -1)];
        Assert.Equal(Now.AddHours(10), BetHistory.PausedUntil(three, Settings(losses: 3), Now));
        Assert.Null(BetHistory.PausedUntil(three, Settings(losses: 4), Now));
        Assert.Null(BetHistory.PausedUntil(three, Settings(losses: 3, hours: 1), Now)); // over already
        Assert.Null(BetHistory.PausedUntil([At(4, "LOSE", -1), At(3, "WIN", 1), At(2, "LOSE", -1)], Settings(losses: 2), Now));
    }

    [Fact]
    public void After_a_pause_the_count_starts_again()
    {
        BetRecord[] bets = [At(40, "LOSE", -1), At(39, "LOSE", -1), At(2, "LOSE", -1)]; // paused long ago, then one more loss
        Assert.Null(BetHistory.PausedUntil(bets, Settings(losses: 2), Now));
    }

    [Theory]
    [InlineData("-17,763: -4 ?", -17763)]
    [InlineData("+3,734: who?", 3734)]
    [InlineData("5,167 on \"yes\": title", 5167)]
    [InlineData("+0: refunded", 0)]
    [InlineData("no number", null)]
    [InlineData(null, null)]
    public void Points_of_old_bets_come_from_their_text(string? text, int? points) =>
        Assert.Equal(points, AnalyticsStore.PointsInText(text));

    [Fact]
    public void Bets_are_read_back_with_old_lines_and_without_points_samples()
    {
        using var dir = new TempDir();
        Directory.CreateDirectory(Path.Combine(dir.Path, "analytics"));
        File.WriteAllText(Path.Combine(dir.Path, "analytics", "x.jsonl"),
            "{\"x\":1000,\"y\":10,\"z\":\"Watch\"}\n{\"x\":2000,\"a\":\"WATCH_STREAK\",\"t\":\"450\"}\n{\"x\":3000,\"a\":\"LOSE\",\"t\":\"-1,200: old\"}\n");
        var store = new AnalyticsStore(new MinerPaths(dir.Path), NullLogger<AnalyticsStore>.Instance);
        store.AnnotateBet(Make.Channel("x"), "WIN", "+500: new", "ev1", 500, BetStrategy.SmartMoney);

        var bets = store.ReadBets("x");

        Assert.Equal(2, bets.Count);
        Assert.Equal(new BetRecord(3000, "LOSE", -1200, null, null), bets[0]);
        Assert.Equal(("WIN", 500, "ev1", "SmartMoney"), (bets[1].Type, bets[1].Points, bets[1].Id, bets[1].Strategy));
        Assert.Equal(2, store.Read("x", DateTimeOffset.MinValue).Annotations.Count(a => a.Type is "WIN" or "LOSE")); // the chart still has them
    }
}
