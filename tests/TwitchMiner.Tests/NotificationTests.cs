using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using TwitchMiner.Analytics;
using TwitchMiner.Config;
using TwitchMiner.Dashboard;
using TwitchMiner.Mining;
using TwitchMiner.Notifications;
using TwitchMiner.Predictions;
using TwitchMiner.PubSub;
using TwitchMiner.Twitch;

namespace TwitchMiner.Tests;

/// <summary>Answers requests from a function and remembers them; nothing goes to the network.</summary>
internal sealed class FakeHttp(Func<HttpRequestMessage, string, HttpResponseMessage> answer) : HttpMessageHandler
{
    public List<(string Url, JsonNode? Body)> Requests { get; } = [];

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(json) };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        lock (Requests)
            Requests.Add((request.RequestUri!.ToString(), body.Length == 0 ? null : JsonNode.Parse(body)));
        return answer(request, body);
    }

    public async Task<List<(string Url, JsonNode? Body)>> WaitForAsync(int count, string urlPart = "")
    {
        for (var i = 0; i < 250; i++)
        {
            lock (Requests)
                if (Requests.Where(r => r.Url.Contains(urlPart)).ToList() is var found && found.Count >= count)
                    return found;
            await Task.Delay(20);
        }
        throw new TimeoutException($"No {count} requests to \"{urlPart}\"");
    }
}

public partial class NotificationTests
{
    private const string Token = "123456:AAbb-cc_dd";
    private const string Hook = "https://discord.com/api/webhooks/1/secretsecret";

    private static NotificationOptions AllThree() => new()
    {
        Telegram = new() { Token = Token, ChatId = "42" },
        Discord = new() { WebhookUrl = Hook },
        Webhook = new() { Url = "http://homeassistant.local:8123/api/webhook/abc" },
    };

    private static Notification Won(string text = "Who wins?", string? account = null) => new(NotificationEvent.BetResult, "betWon", account, "some_streamer_",
        "some_streamer_: won 500", text, [("points", "500")], new DateTimeOffset(2026, 12, 27, 10, 0, 0, TimeSpan.Zero));

    [Fact]
    public void Telegram_gets_plain_text()
    {
        var (url, body) = NotificationSender.Request(AllThree(), NotificationTarget.Telegram, Won(account: "second"));
        Assert.Equal($"https://api.telegram.org/bot{Token}/sendMessage", url);
        Assert.Equal("42", body["chat_id"]!.GetValue<string>());
        Assert.Equal("🏆 [second] some_streamer_: won 500\nWho wins?", body["text"]!.GetValue<string>());
        Assert.False(body.ContainsKey("parse_mode")); // names with _ would break Markdown
    }

    [Fact]
    public void Discord_text_is_escaped_and_pings_nobody()
    {
        var (_, body) = NotificationSender.Request(AllThree(), NotificationTarget.Discord, Won("@everyone *hi* https://x.y/a_b_c"));
        Assert.Equal("🏆 some\\_streamer\\_: won 500\n@everyone \\*hi\\* https://x.y/a_b_c", body["content"]!.GetValue<string>());
        Assert.Empty(body["allowed_mentions"]!["parse"]!.AsArray());
    }

    [Fact]
    public void Webhook_gets_the_parts_separately()
    {
        var (_, body) = NotificationSender.Request(AllThree(), NotificationTarget.Webhook, Won());
        Assert.Equal("""{"event":"betResult","type":"betWon","account":null,"channel":"some_streamer_","title":"some_streamer_: won 500","text":"Who wins?","data":{"points":"500"},"time":"2026-12-27T10:00:00Z"}""",
            body.ToJsonString());
        // A test must not look like a real event to an automation
        var (_, test) = NotificationSender.Request(AllThree(), NotificationTarget.Webhook, Won() with { Type = "test" });
        Assert.Equal("test", test["event"]!.GetValue<string>());
    }

    [Fact]
    public void Long_texts_are_cut_without_splitting_an_emoji()
    {
        Assert.Equal("abc", NotificationSender.Cut("abc", 3));
        Assert.Equal("ab…", NotificationSender.Cut("abcd", 3));
        Assert.Equal("a…", NotificationSender.Cut("a🏆bcd", 3));
        var (_, body) = NotificationSender.Request(AllThree(), NotificationTarget.Discord, Won(new string('x', 5000)));
        Assert.Equal(2000, body["content"]!.GetValue<string>().Length);
    }

    [Theory]
    [InlineData(NotificationTarget.Telegram, "../evil", false)]
    [InlineData(NotificationTarget.Telegram, Token, true)]
    [InlineData(NotificationTarget.Discord, Hook, true)]
    [InlineData(NotificationTarget.Discord, "https://ptb.discord.com/api/webhooks/1/x", true)]
    [InlineData(NotificationTarget.Discord, "https://evildiscord.com/api/webhooks/1/x", false)]
    [InlineData(NotificationTarget.Discord, "http://discord.com/api/webhooks/1/x", false)]
    [InlineData(NotificationTarget.Webhook, "http://192.168.1.5:8123/hook", true)]
    [InlineData(NotificationTarget.Webhook, "file:///c:/x", false)]
    [InlineData(NotificationTarget.Webhook, "homeassistant/hook", false)]
    public void Wrong_addresses_are_named(NotificationTarget target, string value, bool fine)
    {
        var options = new NotificationOptions { Telegram = new() { Token = value }, Discord = new() { WebhookUrl = value }, Webhook = new() { Url = value } };
        Assert.Equal(fine, NotificationSender.Problem(options, target) is null);
    }

    [Theory]
    [InlineData(200, "{\"ok\":true}", null, false, null)]
    [InlineData(400, "{\"ok\":false,\"description\":\"Bad Request: chat not found\"}", "HTTP 400: Bad Request: chat not found", false, null)]
    [InlineData(429, "{\"parameters\":{\"retry_after\":7}}", "HTTP 429", true, 7.0)]
    [InlineData(429, "{\"message\":\"You are being rate limited.\",\"retry_after\":0.5}", "HTTP 429: You are being rate limited.", true, 0.5)]
    [InlineData(502, "<html>", "HTTP 502", true, null)]
    public async Task Answers_are_explained_and_only_temporary_errors_retried(int status, string answer, string? error, bool retry, double? wait)
    {
        var sender = new NotificationSender(new HttpClient(new FakeHttp((_, _) => FakeHttp.Json(answer, (HttpStatusCode)status))));
        var result = await sender.SendAsync(AllThree(), NotificationTarget.Telegram, Won(), default);
        Assert.Equal((error, retry, wait), (result.Error, result.Retry, result.Wait?.TotalSeconds));
    }

    [Fact]
    public void The_last_chat_that_wrote_to_the_bot_is_found()
    {
        var updates = JsonNode.Parse("""
            { "ok": true, "result": [
              { "message": { "chat": { "id": 1, "first_name": "Old" } } },
              { "message": { "chat": { "id": -1001234567890, "title": "My group" } } },
              { "callback_query": {} } ] }
            """);
        Assert.Equal(("-1001234567890", "My group"), NotificationSender.LastChat(updates));
        Assert.Null(NotificationSender.LastChat(JsonNode.Parse("""{ "ok": true, "result": [] }""")));
    }

    // === Texts ===

    [Fact]
    public void Texts_follow_the_language_and_fall_back_to_english()
    {
        Assert.Equal("abc в эфире", Notifier.Text("ru", "n.streamOnline", [("channel", "abc")]));
        Assert.Equal("abc is live", Notifier.Text("xx", "n.streamOnline", [("channel", "abc")]));
        // A value with braces is not filled in again
        Assert.Equal("a: bet {points} on \"x\"", Notifier.Text("en", "n.betPlaced", [("channel", "a"), ("points", "{points}"), ("outcome", "x")]));
    }

    [GeneratedRegex("\"(n\\.[\\w.]+)\"")]
    private static partial Regex TextKey();

    [Fact]
    public void Every_text_the_miner_sends_exists()
    {
        var english = JsonNode.Parse(DashboardServer.Translation("en.json")!)!.AsObject();
        var source = Path.GetDirectoryName(Repo.File("src/TwitchMiner/Program.cs"))!;
        var used = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar))
            .SelectMany(f => TextKey().Matches(File.ReadAllText(f)).Select(m => m.Groups[1].Value)).ToHashSet();
        Assert.True(used.Count >= 15);
        Assert.Empty(used.Except(english.Select(p => p.Key)));
        Assert.Empty(english.Select(p => p.Key).Where(k => k.StartsWith("n.")).Except(used));
    }

    // === Settings ===

    [Fact]
    public void The_page_never_sees_secrets_and_gives_masks_back()
    {
        var saved = AllThree();
        var page = NotificationSettings.ForPage(saved);
        var text = page.ToJsonString();
        Assert.DoesNotContain("AAbb", text);
        Assert.DoesNotContain("secretsecret", text);
        Assert.DoesNotContain("homeassistant", text);

        page["events"]!["streamOnline"] = true;
        page["discord"]!["webhookUrl"] = "";              // cleared
        page["webhook"]!["url"] = "••••••••old1";         // the mask of an earlier value
        var file = NotificationSettings.ForFile(NotificationSettings.FromPage(page, saved));

        Assert.Equal(Token, file["telegram"]!["token"]!.GetValue<string>());
        Assert.Equal("", file["discord"]!["webhookUrl"]!.GetValue<string>());
        Assert.Equal(saved.Webhook.Url, file["webhook"]!["url"]!.GetValue<string>());
        Assert.True(file["events"]!["streamOnline"]!.GetValue<bool>());
        Assert.Empty(ConfigSchema.UnknownKeys(new JsonObject { ["notifications"] = file }));
    }

    [Fact]
    public void Short_secrets_are_masked_whole() => Assert.DoesNotContain("abc", NotificationSettings.Mask("123abc"));

    // === Delivery ===

    private static Notifier Create(NotificationOptions options, FakeHttp http) =>
        new(new FixedOptions<MinerOptions>(new MinerOptions { Notifications = options }), NullLogger<Notifier>.Instance,
            new NotificationSender(new HttpClient(http)));

    [Fact]
    public async Task Events_go_to_every_filled_in_service_and_only_when_switched_on()
    {
        var http = new FakeHttp((_, _) => FakeHttp.Json("{}"));
        var notifier = Create(AllThree(), http);
        await notifier.StartAsync(default);
        notifier.Send(NotificationEvent.StreamOnline, null, "a", "n.streamOnline", [("channel", "a")]); // off by default
        notifier.Send(NotificationEvent.DropClaimed, null, null, "n.dropClaimed", [("drop", "Hat")]);
        var sent = await http.WaitForAsync(3);
        await notifier.StopAsync(default);

        Assert.Equal(3, sent.Count);
        Assert.Contains(sent, r => r.Body?["text"]?.GetValue<string>() == "📦 Drop claimed: Hat");
        Assert.Contains(sent, r => r.Body?["content"]?.GetValue<string>() == "📦 Drop claimed: Hat");
        Assert.Contains(sent, r => r.Body?["event"]?.GetValue<string>() == "dropClaimed");
    }

    [Fact]
    public async Task A_service_that_refuses_does_not_stop_the_others()
    {
        var http = new FakeHttp((r, _) => FakeHttp.Json("{}", r.RequestUri!.Host == "api.telegram.org" ? HttpStatusCode.Unauthorized : HttpStatusCode.OK));
        var notifier = Create(AllThree(), http);
        await notifier.StartAsync(default);
        for (var i = 0; i < 2; i++)
            notifier.Send(NotificationEvent.DropClaimed, null, null, "n.dropClaimed", [("drop", "Hat")]);
        Assert.Equal(2, (await http.WaitForAsync(2, "discord")).Count);
        Assert.Equal(2, (await http.WaitForAsync(2, "telegram")).Count); // one try each
        await notifier.StopAsync(default);
    }

    [Fact]
    public void Claimed_drops_are_remembered_across_restarts()
    {
        using var dir = new TempDir();
        ClaimedDrops New() => new(new MinerPaths(dir.Path), NullLogger<ClaimedDrops>.Instance);
        var first = New();
        Assert.True(first.Add("a"));
        Assert.False(first.Add("a"));
        Assert.False(New().Add("a"));
        Assert.True(New().Add("b"));
    }

    // === From a prediction to the message, with Twitch faked ===

    private sealed class BetRig : IAsyncDisposable
    {
        public TempDir Dir { get; } = new();
        public FakeHttp Twitch { get; }
        public FakeHttp Messages { get; } = new((_, _) => FakeHttp.Json("{}"));
        public PredictionService Service { get; private set; } = null!;
        public AnalyticsStore Analytics { get; }
        public Channel Channel { get; }
        private readonly Notifier _notifier;
        private int _next;

        private BetRig(BetSettings bet)
        {
            Twitch = new FakeHttp((r, _) => FakeHttp.Json(r.RequestUri!.Host == "id.twitch.tv"
                ? $$"""{ "user_id": "1", "login": "me", "client_id": "{{TwitchConstants.ClientId}}" }"""
                : """{ "data": { "makePrediction": { "error": null } } }"""));
            Analytics = new AnalyticsStore(new MinerPaths(Dir.Path), NullLogger<AnalyticsStore>.Instance);
            Channel = Make.Channel("streamer", online: true, points: 10_000, settings: new ChannelSettings { MakePredictions = true, Bet = bet });
            _notifier = Create(new NotificationOptions { Webhook = new() { Url = "http://hook/" } }, Messages);
        }

        public static async Task<BetRig> CreateAsync(BetSettings bet)
        {
            var rig = new BetRig(bet);
            var paths = new MinerPaths(rig.Dir.Path);
            await File.WriteAllTextAsync(paths.AuthFile, """{ "accessToken": "test", "deviceId": "test" }""");
            var http = new HttpClient(rig.Twitch);
            var account = new AccountNotifier(rig._notifier, "main");
            var auth = new AuthService(http, paths, account, NullLogger<AuthService>.Instance);
            await auth.EnsureLoggedInAsync(default);
            var registry = new ChannelRegistry();
            registry.TryAdd(rig.Channel);
            var api = new TwitchApi(new GqlClient(http, auth, NullLogger<GqlClient>.Instance), NullLogger<TwitchApi>.Instance);
            rig.Service = new PredictionService(registry, api, rig.Analytics, account, NullLogger<PredictionService>.Instance);
            await rig._notifier.StartAsync(default);
            return rig;
        }

        /// <summary>Opens a prediction that is bet on at once.</summary>
        public string Open()
        {
            var id = "ev" + ++_next;
            Service.OnChannelEvent(new PubSubMessage("predictions-channel-v1", Channel.Id, JsonNode.Parse($$"""
                { "type": "event-created", "data": { "event": { "id": "{{id}}", "status": "ACTIVE", "title": "Win?", "prediction_window_seconds": 60,
                  "created_at": "{{DateTimeOffset.UtcNow:O}}", "outcomes": [
                    { "id": "yes", "title": "Yes", "total_users": 9, "total_points": 900 }, { "id": "no", "title": "No", "total_users": 1, "total_points": 100 } ] } } }
                """)!), default);
            return id;
        }

        public void User(string type, string id, string result = "null") =>
            Service.OnUserEvent(new PubSubMessage("predictions-user-v1", "1",
                JsonNode.Parse($$"""{ "type": "{{type}}", "data": { "prediction": { "event_id": "{{id}}", "result": {{result}} } } }""")!));

        public async Task<int> StakeAsync(int number) =>
            (await Twitch.WaitForAsync(number, "gql"))[number - 1].Body!["variables"]!["input"]!["points"]!.GetValue<int>();

        public async ValueTask DisposeAsync()
        {
            await _notifier.StopAsync(default);
            Dir.Dispose();
        }
    }

    // 59.8 s before the end of a 60 s window: the bet goes out 0.2 s after the prediction opens
    private static BetSettings Bet(int limit = 0, int losses = 0) => new()
    {
        Strategy = BetStrategy.MostVoted, Percentage = 10, DelayMode = BetDelayMode.FromEnd, Delay = 59.8, DailyLossLimit = limit, PauseAfterLosses = losses,
    };

    [Fact]
    public async Task The_daily_limit_lowers_the_last_bet_then_stops_betting()
    {
        await using var rig = await BetRig.CreateAsync(Bet(limit: 1500));
        var first = rig.Open();
        Assert.Equal(1000, await rig.StakeAsync(1));
        rig.User("prediction-made", first);

        var second = rig.Open();
        Assert.Equal(500, await rig.StakeAsync(2)); // the first bet is still open, so only 500 are left
        rig.User("prediction-made", second);
        rig.User("prediction-result", first, """{ "type": "LOSE", "points_won": 0 }""");

        rig.Open();
        var messages = await rig.Messages.WaitForAsync(2);
        Assert.Equal(["betLost", "betLimit"], messages.Select(m => m.Body!["type"]!.GetValue<string>()));
        Assert.Equal("streamer: lost 1,000 on \"Yes\"", messages[0].Body!["title"]!.GetValue<string>());
        Assert.Equal("Win?", messages[0].Body!["text"]!.GetValue<string>());
        Assert.Equal(2, rig.Twitch.Requests.Count(r => r.Url.Contains("gql"))); // no third bet
    }

    [Fact]
    public async Task Losses_in_a_row_stop_betting_and_are_reported_once()
    {
        await using var rig = await BetRig.CreateAsync(Bet(losses: 2));
        for (var i = 1; i <= 2; i++)
        {
            var id = rig.Open();
            await rig.StakeAsync(i);
            rig.User("prediction-made", id);
            rig.User("prediction-result", id, """{ "type": "LOSE", "points_won": 0 }""");
        }
        rig.Open();
        await rig.Messages.WaitForAsync(3);
        rig.Open();
        await Task.Delay(600);
        Assert.Equal(["betLost", "betLost", "betPaused"], rig.Messages.Requests.Select(m => m.Body!["type"]!.GetValue<string>()));
        Assert.Equal(2, rig.Twitch.Requests.Count(r => r.Url.Contains("gql")));
    }

    [Fact]
    public async Task A_win_is_recorded_with_its_strategy()
    {
        await using var rig = await BetRig.CreateAsync(Bet());
        var id = rig.Open();
        await rig.StakeAsync(1);
        rig.User("prediction-made", id);
        rig.User("prediction-result", id, """{ "type": "WIN", "points_won": 1111 }""");
        var bets = rig.Analytics.ReadBets("streamer");
        Assert.Equal([("PREDICTION_MADE", 1000), ("WIN", 111)], bets.Select(b => (b.Type, b.Points)));
        Assert.All(bets, b => Assert.Equal((id, "MostVoted"), (b.Id, b.Strategy)));
    }
}
