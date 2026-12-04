using System.Text.Json.Nodes;
using TwitchMiner.Config;
using TwitchMiner.Drops;
using TwitchMiner.Mining;

namespace TwitchMiner.Tests;

public class DropsTests
{
    private static readonly DateTimeOffset Now = Make.Now;

    /// <summary>A DropCampaignDetails node shaped like Twitch's.</summary>
    private const string CampaignJson = """
        {
          "id": "camp1", "name": "Winter Event",
          "startAt": "2026-12-01T00:00:00Z", "endAt": "2026-12-31T00:00:00Z",
          "accountLinkURL": "https://example.com/link",
          "self": { "isAccountConnected": true },
          "game": { "id": "g1", "name": "dead by daylight", "displayName": "Dead by Daylight", "slug": "dead-by-daylight" },
          "allow": { "isEnabled": true, "channels": [ { "id": "100", "name": "SomeStreamer" } ] },
          "timeBasedDrops": [
            { "id": "d1", "name": "first", "requiredMinutesWatched": 60,
              "startAt": "2026-12-01T00:00:00Z", "endAt": "2026-12-31T00:00:00Z",
              "benefitEdges": [ { "benefit": { "id": "b1", "name": "Badge" } } ],
              "self": { "currentMinutesWatched": 45, "isClaimed": false, "dropInstanceID": "inst-1" } },
            { "id": "d2", "name": "second", "requiredMinutesWatched": 180,
              "startAt": "2026-12-01T00:00:00Z", "endAt": "2026-12-31T00:00:00Z",
              "preconditionDrops": [ { "id": "d1" } ],
              "benefitEdges": [ { "benefit": { "id": "b2", "name": "Charm" } }, { "benefit": { "id": "b3", "name": "Charm" } } ] }
          ]
        }
        """;

    private static DropCampaign Parse(string json = CampaignJson) => DropCampaign.Parse(JsonNode.Parse(json)!)!;

    [Fact]
    public void Parses_the_campaign_its_drops_and_progress()
    {
        var c = Parse();
        Assert.Equal("camp1", c.Id);
        Assert.Equal("Dead by Daylight", c.Game.DisplayName);
        Assert.Equal("dead-by-daylight", c.GameSlug);
        Assert.True(c.IsAccountLinked);
        Assert.Equal([new AllowedChannel("100", "somestreamer")], c.AllowedChannels);
        Assert.Equal(2, c.Drops.Count);
        var first = c.Drops[0];
        Assert.Equal("Badge", first.Name);
        Assert.Equal(60, first.RequiredMinutes);
        Assert.Equal(45, first.CurrentMinutes);
        Assert.Equal("inst-1", first.InstanceId);
        Assert.Equal("Charm", c.Drops[1].Name); // duplicate benefit names collapse
        Assert.Equal(["d1"], c.Drops[1].PreconditionIds);
    }

    [Fact]
    public void Missing_id_or_game_is_not_a_campaign()
    {
        Assert.Null(DropCampaign.Parse(JsonNode.Parse("""{ "name": "x", "game": { "id": "g" } }""")!));
        Assert.Null(DropCampaign.Parse(JsonNode.Parse("""{ "id": "x" }""")!));
    }

    [Fact]
    public void Disabled_allow_list_means_any_channel()
    {
        var c = Parse(CampaignJson.Replace("\"isEnabled\": true", "\"isEnabled\": false"));
        Assert.Empty(c.AllowedChannels);
        Assert.True(c.AllowsChannel("anything"));
    }

    [Fact]
    public void Allow_list_limits_the_channels()
    {
        var c = Parse();
        Assert.True(c.AllowsChannel("100"));
        Assert.False(c.AllowsChannel("200"));
    }

    [Fact]
    public void A_drop_waits_for_its_precondition()
    {
        var c = Parse();
        Assert.Equal(["d1"], c.EarnableDrops(Now).Select(d => d.Id));
        c.Drops[0].IsClaimed = true;
        Assert.Equal(["d2"], c.EarnableDrops(Now).Select(d => d.Id));
    }

    [Fact]
    public void Minutes_to_next_drop_is_the_closest_one()
    {
        var c = Parse();
        Assert.Equal(15, c.MinutesToNextDrop(Now));
        c.Drops[0].IsClaimed = true;
        Assert.Equal(180, c.MinutesToNextDrop(Now));
        c.Drops[1].IsClaimed = true;
        Assert.Equal(int.MaxValue, c.MinutesToNextDrop(Now));
    }

    [Fact]
    public void Can_earn_only_while_active_linked_and_with_drops_left()
    {
        var c = Parse();
        Assert.True(c.CanEarn(Now, requireLinked: true));
        Assert.False(c.CanEarn(new DateTimeOffset(2027, 1, 5, 0, 0, 0, TimeSpan.Zero), requireLinked: true)); // ended
        foreach (var d in c.Drops)
            d.IsClaimed = true;
        Assert.False(c.CanEarn(Now, requireLinked: true)); // nothing left
    }

    [Fact]
    public void Unlinked_account_counts_only_when_linking_is_not_required()
    {
        var c = Parse(CampaignJson.Replace("\"isAccountConnected\": true", "\"isAccountConnected\": false"));
        Assert.False(c.CanEarn(Now, requireLinked: true));
        Assert.True(c.CanEarn(Now, requireLinked: false));
    }

    [Fact]
    public void Inventory_progress_updates_a_drop()
    {
        var drop = Parse().Drops[0];
        DropCampaign.ApplySelf(drop, JsonNode.Parse("""{ "currentMinutesWatched": 60, "isClaimed": true }"""));
        Assert.Equal(60, drop.CurrentMinutes);
        Assert.True(drop.IsClaimed);
        Assert.Equal("inst-1", drop.InstanceId); // kept when the update has none
    }

    [Theory]
    [InlineData("Dead by Daylight")]
    [InlineData("dead by daylight")]
    [InlineData("DEAD-BY-DAYLIGHT")]
    public void Game_names_match_display_name_name_or_slug(string configured)
    {
        Assert.True(DropsHunter.GameMatches(Parse(), configured));
        Assert.True(DropsHunter.GameNameMatches(JsonNode.Parse("""{ "displayName": "Dead by Daylight", "name": "dead by daylight", "slug": "dead-by-daylight" }"""), [configured]));
    }

    [Fact]
    public void Other_games_do_not_match() => Assert.False(DropsHunter.GameMatches(Parse(), "Genshin Impact"));

    private static DropCampaign Campaign(string id, string game, int requiredMinutes, int current = 0) =>
        Parse(CampaignJson
            .Replace("\"camp1\"", $"\"{id}\"")
            .Replace("""{ "id": "g1", "name": "dead by daylight", "displayName": "Dead by Daylight", "slug": "dead-by-daylight" }""",
                $$"""{ "id": "{{game}}-id", "name": "{{game.ToLowerInvariant()}}", "displayName": "{{game}}" }""")
            .Replace("\"requiredMinutesWatched\": 60", $"\"requiredMinutesWatched\": {requiredMinutes}")
            .Replace("\"currentMinutesWatched\": 45", $"\"currentMinutesWatched\": {current}"));

    [Fact]
    public void Wanted_campaigns_follow_the_game_order_then_the_closest_drop()
    {
        var zzzSlow = Campaign("zzz-slow", "Zenless Zone Zero", 120);
        var zzzFast = Campaign("zzz-fast", "Zenless Zone Zero", 120, current: 100);
        var dbd = Campaign("dbd", "Dead by Daylight", 60);
        var other = Campaign("other", "Some Other Game", 10);
        var config = new DropsOptions { Games = ["Zenless Zone Zero", "Dead by Daylight"] };

        var wanted = DropsHunter.WantedCampaigns([dbd, other, zzzSlow, zzzFast], config, Now);

        Assert.Equal(["zzz-fast", "zzz-slow", "dbd"], wanted.Select(c => c.Id));
    }

    [Fact]
    public void Wanted_campaigns_skip_finished_ones()
    {
        var done = Campaign("done", "Dead by Daylight", 60);
        foreach (var d in done.Drops)
            d.IsClaimed = true;
        Assert.Empty(DropsHunter.WantedCampaigns([done], new DropsOptions { Games = ["Dead by Daylight"] }, Now));
    }

    private static Channel Live(string login, string? gameId, params string[] campaignIds)
    {
        var ch = Make.Channel(login, online: true);
        ch.Game = gameId is null ? null : new GameInfo(gameId, "", "");
        ch.CampaignIds = campaignIds;
        return ch;
    }

    [Fact]
    public void A_channel_counts_when_live_on_the_game_and_listing_the_campaign()
    {
        var c = Parse(CampaignJson.Replace("\"isEnabled\": true", "\"isEnabled\": false"));
        Assert.True(DropsHunter.Counts(Live("x", "g1", "camp1"), [c]));
        Assert.False(DropsHunter.Counts(Live("x", "other-game", "camp1"), [c]));  // switched game
        Assert.False(DropsHunter.Counts(Live("x", "g1"), [c]));                    // drops turned off
        Assert.False(DropsHunter.Counts(Live("x", null, "camp1"), [c]));           // no category
        var offline = Live("x", "g1", "camp1");
        offline.SetOffline();
        Assert.False(DropsHunter.Counts(offline, [c]));
    }

    [Fact]
    public void A_channel_outside_the_allow_list_does_not_count()
    {
        var c = Parse(); // allows only channel id 100
        Assert.False(DropsHunter.Counts(Live("x", "g1", "camp1"), [c])); // its id is "id-x"
    }
}
