using System.Text.Json.Nodes;
using TwitchMiner.Dashboard;
using TwitchMiner.Twitch;

namespace TwitchMiner.Tests;

/// <summary>A test that talks to the real Twitch; runs only with TWITCHMINER_LIVE_TESTS=1
/// (the daily twitch-check.yml workflow sets it; the build workflow never does).</summary>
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

    /// <summary>Catches Twitch changing its game search, used to pick the exact game names drops match on.</summary>
    [LiveFact]
    public async Task Game_search_still_works()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        var result = await DashboardServer.SearchGamesAsync(http, "just chatting", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Contains(result, g => g!["name"]!.GetValue<string>() == "Just Chatting");
    }

    /// <summary>
    /// Every GQL operation's hash is still known to Twitch. Sent anonymously and without variables: Twitch looks
    /// the hash up first (an outdated one gives PersistedQueryNotFound) and then stops at the missing variables,
    /// so nothing is executed, mutations included. Runs daily in GitHub Actions (twitch-check.yml).
    /// </summary>
    [LiveFact]
    public async Task Gql_hashes_are_known_to_twitch()
    {
        var operations = typeof(GqlOperations).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Select(f => f.GetValue(null)).OfType<GqlOperation>().ToList();
        Assert.NotEmpty(operations);

        var body = new JsonArray(operations.Select(op => (JsonNode?)new JsonObject
        {
            ["operationName"] = op.Name,
            ["variables"] = new JsonObject(),
            ["extensions"] = new JsonObject { ["persistedQuery"] = new JsonObject { ["version"] = 1, ["sha256Hash"] = op.Hash } },
        }).ToArray());
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        // Twitch often answers the first request of a fresh process with a lone {"data":{}}: ask again then
        var text = "";
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, TwitchConstants.GqlUrl)
            {
                Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json"),
            };
            request.Headers.TryAddWithoutValidation("Client-Id", TwitchConstants.ClientId);
            request.Headers.TryAddWithoutValidation("User-Agent", TwitchConstants.AppUserAgent);
            using var response = await http.SendAsync(request);
            text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {text}");
            if (JsonNode.Parse(text) is JsonArray { Count: > 1 })
                break;
        }

        var answers = Assert.IsType<JsonArray>(JsonNode.Parse(text));
        Assert.True(operations.Count == answers.Count, $"Expected {operations.Count} answers: {text[..Math.Min(text.Length, 400)]}");
        var outdated = operations.Where((op, i) => answers[i]?.ToJsonString().Contains("PersistedQueryNotFound", StringComparison.OrdinalIgnoreCase) == true)
            .Select(op => op.Name);
        Assert.Empty(outdated); // update these hashes in TwitchConstants.cs
    }
}
