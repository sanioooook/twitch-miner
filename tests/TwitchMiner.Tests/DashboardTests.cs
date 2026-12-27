using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TwitchMiner.Config;
using TwitchMiner.Dashboard;

namespace TwitchMiner.Tests;

public class DashboardTests
{
    [Theory]
    [InlineData("localhost", "localhost:5012", "GET", null, null, true)]
    [InlineData("localhost", "127.0.0.1:5012", "GET", null, null, true)]
    [InlineData("localhost", "evil.example:5012", "GET", null, null, false)]             // DNS rebinding
    [InlineData("+", "192.168.1.10:5012", "GET", null, null, true)]                    // LAN mode
    [InlineData("localhost", "localhost:5012", "POST", "http://localhost:5012", "application/json", true)]
    [InlineData("localhost", "localhost:5012", "POST", null, "application/json; charset=utf-8", true)]
    [InlineData("localhost", "localhost:5012", "POST", "http://evil.example", "application/json", false)] // foreign page
    [InlineData("localhost", "localhost:5012", "POST", "http://localhost:5012", "text/plain", false)]    // no-preflight form post
    [InlineData("localhost", "localhost:5012", "POST", null, null, false)]
    [InlineData("localhost", null, "GET", null, null, false)]
    public void Only_this_page_may_change_settings(string configured, string? host, string method, string? origin, string? type, bool trusted) =>
        Assert.Equal(trusted, DashboardServer.IsTrusted(configured, host, method, origin, type));

    [Theory]
    [InlineData("second", true)]
    [InlineData("alt_2-x", true)]
    [InlineData("main", false)]          // the main account's key
    [InlineData("", false)]
    [InlineData("../evil", false)]       // becomes a folder name
    [InlineData("Upper", false)]         // keys are normalized to lower case first
    [InlineData("a-very-long-account-name-over-32-chars", false)]
    public void Account_names_are_safe_folder_names(string key, bool valid) =>
        Assert.Equal(valid, DashboardServer.IsValidAccountName(key));

    [Fact]
    public void Account_keys_are_trimmed_and_lower_case() =>
        Assert.Equal("second", Accounts.AccountsSupervisor.KeyOf("  Second "));

    [Fact]
    public void Search_needs_two_characters()
    {
        Assert.Null(DashboardServer.SearchRequest(" a "));
        using var request = DashboardServer.SearchRequest("zzz")!;
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.True(request.Headers.Contains("Client-Id"));
        Assert.False(request.Headers.Contains("Authorization")); // anonymous: never sends the account token
    }

    [Fact]
    public void Search_results_are_flattened_for_the_page()
    {
        var json = JsonNode.Parse("""
            { "data": { "searchFor": { "channels": { "items": [
              { "login": "live_one", "displayName": "Live_One", "followers": { "totalCount": 1234 },
                "stream": { "game": { "displayName": "Zenless Zone Zero" } }, "profileImageURL": "https://x/a.png" },
              { "login": "sleepy", "displayName": null, "followers": null, "stream": null, "profileImageURL": null },
              { "displayName": "no login" }
            ] } } } }
            """);
        var result = DashboardServer.ParseSearch(json)!;

        Assert.Equal(2, result.Count);
        Assert.Equal("Live_One", result[0]!["name"]!.GetValue<string>());
        Assert.Equal(1234, result[0]!["followers"]!.GetValue<int>());
        Assert.True(result[0]!["live"]!.GetValue<bool>());
        Assert.Equal("Zenless Zone Zero", result[0]!["game"]!.GetValue<string>());
        Assert.Equal("sleepy", result[1]!["name"]!.GetValue<string>());
        Assert.False(result[1]!["live"]!.GetValue<bool>());
        Assert.Equal(0, result[1]!["followers"]!.GetValue<int>());
    }

    [Fact]
    public void Search_errors_are_not_a_result()
    {
        Assert.Null(DashboardServer.ParseSearch(JsonNode.Parse("""{ "errors": [ { "message": "x" } ] }""")));
        Assert.Null(DashboardServer.ParseSearch(null));
    }

    [Fact]
    public void Search_returns_at_most_ten()
    {
        var items = new JsonArray(Enumerable.Range(0, 15).Select(i => (JsonNode?)new JsonObject { ["login"] = "c" + i }).ToArray());
        var json = new JsonObject { ["data"] = new JsonObject { ["searchFor"] = new JsonObject { ["channels"] = new JsonObject { ["items"] = items } } } };
        Assert.Equal(10, DashboardServer.ParseSearch(json)!.Count);
    }

    [Fact]
    public async Task Game_search_needs_two_characters_and_asks_for_games()
    {
        Assert.Null(DashboardServer.GameSearchRequest("g"));
        using var request = DashboardServer.GameSearchRequest(" genshin ")!;
        Assert.False(request.Headers.Contains("Authorization"));
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!;
        Assert.Contains("games{", body["query"]!.GetValue<string>());
        Assert.Equal("genshin", body["variables"]!["q"]!.GetValue<string>());
    }

    [Fact]
    public void Game_results_carry_the_exact_twitch_name()
    {
        var json = JsonNode.Parse("""
            { "data": { "searchFor": { "games": { "items": [
              { "name": "Genshin Impact", "displayName": "Genshin Impact", "boxArtURL": "https://x/g.jpg", "viewersCount": 2050 },
              { "name": "Granhistoria: Genshi Sekaiki", "displayName": null, "boxArtURL": null, "viewersCount": null },
              { "name": null, "displayName": "" }
            ] } } } }
            """);
        var result = DashboardServer.ParseGameSearch(json)!;

        Assert.Equal(2, result.Count);
        Assert.Equal("Genshin Impact", result[0]!["name"]!.GetValue<string>());
        Assert.Equal(2050, result[0]!["viewers"]!.GetValue<int>());
        Assert.Equal("https://x/g.jpg", result[0]!["box"]!.GetValue<string>());
        Assert.Equal("Granhistoria: Genshi Sekaiki", result[1]!["name"]!.GetValue<string>()); // falls back to name
        Assert.Equal(0, result[1]!["viewers"]!.GetValue<int>());
    }

    [Fact]
    public void Game_search_errors_are_not_a_result_and_at_most_ten_come_back()
    {
        Assert.Null(DashboardServer.ParseGameSearch(JsonNode.Parse("""{ "errors": [ { "message": "x" } ] }""")));
        Assert.Null(DashboardServer.ParseGameSearch(JsonNode.Parse("""{ "data": { "searchFor": { "channels": { "items": [] } } } }""")));
        var items = new JsonArray(Enumerable.Range(0, 15).Select(i => (JsonNode?)new JsonObject { ["displayName"] = "g" + i }).ToArray());
        var json = new JsonObject { ["data"] = new JsonObject { ["searchFor"] = new JsonObject { ["games"] = new JsonObject { ["items"] = items } } } };
        Assert.Equal(10, DashboardServer.ParseGameSearch(json)!.Count);
    }

    [Theory]
    [InlineData("../dashboard.html")]
    [InlineData("EN.json")]
    [InlineData("xx.json")]
    [InlineData("en.txt")]
    public void Only_existing_dictionaries_are_served(string file) => Assert.Null(DashboardServer.Translation(file));
}

/// <summary>Every dictionary has every key the page uses, with the same placeholders as English.</summary>
public partial class TranslationTests
{
    public static readonly string[] Languages = ["en", "uk", "ru", "de", "fr", "es", "it", "pl", "pt", "tr", "ja", "ko", "zh"];

    private static Dictionary<string, string> Dictionary(string lang)
    {
        var json = DashboardServer.Translation(lang + ".json");
        Assert.NotNull(json);
        return JsonNode.Parse(json)!.AsObject().ToDictionary(p => p.Key, p => p.Value!.GetValue<string>());
    }

    private static string Page()
    {
        using var stream = typeof(DashboardServer).Assembly.GetManifestResourceStream("dashboard.html")!;
        return new StreamReader(stream).ReadToEnd();
    }

    [GeneratedRegex(@"\{(\w+)\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"(?<![\w.])t\(""([^""]+)""")]
    private static partial Regex StaticCall();

    [GeneratedRegex(@"data-i18n(?:-ph)?=""([^""]+)""")]
    private static partial Regex Attribute();

    [GeneratedRegex(@"const (\w+) = \[([^\]]*)\]")]
    private static partial Regex JsArray();

    private static HashSet<string> Placeholders(string text) => Placeholder().Matches(text).Select(m => m.Groups[1].Value).ToHashSet();

    public static TheoryData<string> Others() => new(Languages.Skip(1));

    [Theory]
    [MemberData(nameof(Others))]
    public void A_dictionary_has_exactly_the_english_keys(string lang)
    {
        var en = Dictionary("en");
        var other = Dictionary(lang);
        Assert.Empty(en.Keys.Except(other.Keys));   // missing translations
        Assert.Empty(other.Keys.Except(en.Keys));   // leftovers
    }

    [Theory]
    [MemberData(nameof(Others))]
    public void A_dictionary_keeps_the_placeholders(string lang)
    {
        var en = Dictionary("en");
        var wrong = Dictionary(lang)
            .Where(p => en.TryGetValue(p.Key, out var english) && !Placeholders(english).SetEquals(Placeholders(p.Value)))
            .Select(p => p.Key);
        Assert.Empty(wrong);
    }

    [Fact]
    public void Every_language_in_the_list_is_embedded()
    {
        foreach (var lang in Languages)
            Assert.NotNull(DashboardServer.Translation(lang + ".json"));
    }

    /// <summary>Keys the page builds from a prefix and a value list (t("p." + p) and the like).</summary>
    private static IEnumerable<string> DynamicKeys(string page)
    {
        var arrays = JsArray().Matches(page).ToDictionary(m => m.Groups[1].Value,
            m => Regex.Matches(m.Groups[2].Value, "\"(\\w+)\"").Select(x => x.Groups[1].Value).ToList());
        foreach (var p in arrays["PRIORITIES"])
        {
            yield return "p." + p;
            yield return "pd." + p;
        }
        foreach (var f in arrays["FEATURES"])
        {
            yield return "f." + f;
            yield return "f." + f + ".hint";
        }
        foreach (var s in arrays["STRATEGIES"].Select(s => s.StartsWith("Number") ? "Number" : s).Distinct())
        {
            yield return "s." + s;
            yield return "pick." + s;
        }
        foreach (var e in arrays["NOTIFY_EVENTS"])
            yield return "e." + e;
        foreach (var c in Enum.GetNames<ChatPresence>())
            yield return "chat." + c;
        foreach (var d in Enum.GetNames<BetDelayMode>())
            yield return "d." + d;
        foreach (var preset in new[] { "careful", "balanced", "aggressive", "custom" })
        {
            yield return "preset." + preset;
            yield return "preset." + preset + ".hint";
        }
    }

    [Fact]
    public void Every_key_the_page_uses_is_in_english()
    {
        var page = Page();
        var used = StaticCall().Matches(page).Select(m => m.Groups[1].Value)
            .Concat(Attribute().Matches(page).Select(m => m.Groups[1].Value))
            .Where(k => !k.EndsWith('.'))
            .Concat(DynamicKeys(page))
            .ToHashSet();
        Assert.Empty(used.Except(Dictionary("en").Keys).Order());
    }

    [Fact]
    public void The_pages_value_lists_match_the_config_enums()
    {
        var page = Page();
        var arrays = JsArray().Matches(page).ToDictionary(m => m.Groups[1].Value,
            m => Regex.Matches(m.Groups[2].Value, "\"(\\w+)\"").Select(x => x.Groups[1].Value).ToHashSet());
        Assert.True(arrays["PRIORITIES"].SetEquals(Enum.GetNames<Priority>()));
        Assert.True(arrays["STRATEGIES"].SetEquals(Enum.GetNames<BetStrategy>()));
        Assert.True(arrays["NOTIFY_EVENTS"].SetEquals(
            Enum.GetNames<Notifications.NotificationEvent>().Select(System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName)));
    }
}
