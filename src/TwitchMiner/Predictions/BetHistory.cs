using TwitchMiner.Analytics;
using TwitchMiner.Config;

namespace TwitchMiner.Predictions;

/// <summary>Results of a group of bets (a channel, a strategy, everything).</summary>
public sealed record BetTotals(int Won, int Lost, int Refunded, long Net);

/// <summary>Why a bet may not be made now, or how big it may be.</summary>
/// <param name="Allowance">The most points this bet may cost; null = no limit.</param>
/// <param name="PausedUntil">Set while the channel sits out a losing streak.</param>
public sealed record BetLimits(long? Allowance, DateTimeOffset? PausedUntil);

/// <summary>Bet results and limits, worked out from the bet markers in the history (so they survive a restart).</summary>
public static class BetHistory
{
    /// <summary>A bet with no result after this long won't get one we can see (the miner was off when it came).</summary>
    private static readonly TimeSpan OpenFor = TimeSpan.FromHours(24);

    public static BetTotals Totals(IEnumerable<BetRecord> bets)
    {
        int won = 0, lost = 0, refunded = 0;
        long net = 0;
        foreach (var bet in bets)
        {
            switch (bet.Type)
            {
                case "WIN": won++; break;
                case "LOSE": lost++; break;
                case "REFUND": refunded++; break;
                default: continue;
            }
            net += bet.Points;
        }
        return new BetTotals(won, lost, refunded, net);
    }

    /// <param name="bets">The channel's bet markers, oldest first.</param>
    /// <param name="placed">Bets sent by this process that may not be in the history yet: prediction id → stake.</param>
    /// <param name="now">Its offset decides when the day starts.</param>
    public static BetLimits Limits(IReadOnlyList<BetRecord> bets, IReadOnlyDictionary<string, int> placed, BetSettings settings, DateTimeOffset now)
    {
        long? allowance = null;
        if (settings.DailyLossLimit is > 0 and var limit)
        {
            var today = new DateTimeOffset(now.Date, now.Offset).ToUnixTimeMilliseconds();
            var net = Totals(bets.Where(b => b.Time >= today)).Net;
            var finished = bets.Where(b => b.Type != "PREDICTION_MADE" && b.Id is not null).Select(b => b.Id!).ToHashSet();
            var openSince = (now - OpenFor).ToUnixTimeMilliseconds();
            var open = bets.Where(b => b.Type == "PREDICTION_MADE" && b.Id is not null && b.Time >= openSince)
                .Select(b => (Id: b.Id!, b.Points))
                .Concat(placed.Select(p => (Id: p.Key, Points: p.Value)))
                .Where(b => !finished.Contains(b.Id))
                .DistinctBy(b => b.Id)
                .Sum(b => (long)b.Points);
            allowance = Math.Max(0, limit + net - open);
        }
        return new BetLimits(allowance, PausedUntil(bets, settings, now));
    }

    /// <summary>End of the pause after a losing streak, or null when not paused. The count starts again after each
    /// pause; refunds neither add to a streak nor end it.</summary>
    internal static DateTimeOffset? PausedUntil(IEnumerable<BetRecord> bets, BetSettings settings, DateTimeOffset now)
    {
        if (settings.PauseAfterLosses is not (> 0 and var losses) || settings.PauseHours is not (> 0 and var hours))
            return null;
        var streak = 0;
        DateTimeOffset? until = null;
        foreach (var bet in bets)
        {
            if (bet.Type == "WIN")
                streak = 0;
            else if (bet.Type == "LOSE" && ++streak >= losses)
            {
                streak = 0;
                until = DateTimeOffset.FromUnixTimeMilliseconds(bet.Time).ToOffset(now.Offset).AddHours(hours);
            }
        }
        return until > now ? until : null;
    }
}
