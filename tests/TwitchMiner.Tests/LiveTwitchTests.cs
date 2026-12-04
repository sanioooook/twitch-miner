using TwitchMiner.Dashboard;

namespace TwitchMiner.Tests;

/// <summary>A test that talks to the real Twitch; runs only with TWITCHMINER_LIVE_TESTS=1 (never in CI).</summary>
public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("TWITCHMINER_LIVE_TESTS") != "1")
            Skip = "Talks to Twitch: set TWITCHMINER_LIVE_TESTS=1 to run";
    }
}

[Trait("Category", "Live")]
public class LiveTwitchTests
{
    /// <summary>Catches Twitch changing its search API. Searches for Twitch's own channel, which won't be renamed.
    /// Goes through the dashboard's own search code, with a fresh client (the case Twitch sometimes answers empty).</summary>
    [LiveFact]
    public async Task Channel_search_still_works()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        var result = await DashboardServer.SearchAsync(http, "twitch", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Contains(result, c => c!["login"]!.GetValue<string>() == "twitch");
    }
}
