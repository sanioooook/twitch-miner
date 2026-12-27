using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using TwitchMiner.Config;
using TwitchMiner.Dashboard;

namespace TwitchMiner.Tests;

internal static class Repo
{
    /// <summary>A file of the repository, found by walking up from the test output folder.</summary>
    public static string File(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (System.IO.File.Exists(candidate))
                return candidate;
        }
        throw new FileNotFoundException(relative);
    }
}

public class ConfigTests
{
    private static MinerOptions Bind(string file) =>
        new ConfigurationBuilder().AddJsonFile(file).Build().Get<MinerOptions>()!;

    [Fact]
    public void The_example_config_loads_with_every_documented_option()
    {
        var options = Bind(Repo.File("src/TwitchMiner/config.example.json"));

        Assert.Equal(["streamer_one", "streamer_two", "paused_streamer", "streamer_three"], options.Channels.Select(c => c.Login));
        Assert.False(options.Channels[2].Enabled);
        var three = options.Channels[3].Settings!;
        Assert.True(three.MakePredictions);
        Assert.Equal(ChatPresence.Never, three.Chat);
        Assert.Equal(BetStrategy.MostVoted, three.Bet!.Strategy);
        Assert.Equal(BetDelayMode.Percentage, three.Bet.DelayMode);
        Assert.Equal(0.4, three.Bet.Delay);
        Assert.Equal([Priority.Drops, Priority.Streak, Priority.Order], options.Priority);
        Assert.Equal(["Zenless Zone Zero"], options.Drops.Games);
        Assert.Equal(BetStrategy.Smart, options.Defaults.Bet!.Strategy);
        Assert.Equal(5012, options.Dashboard.Port);
        Assert.Equal(0, options.Defaults.Bet.DailyLossLimit);
        Assert.Equal(12, options.Defaults.Bet.PauseHours);
        Assert.True(options.Notifications.Events.DropClaimed);
        Assert.False(options.Notifications.Events.StreamOnline);
        Assert.Equal("", options.Notifications.Telegram.Token);
        Assert.Empty(options.Accounts);
    }

    [Fact]
    public void The_starter_config_of_a_first_start_loads()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.File("config.json"), Program.StarterConfig);
        var options = Bind(dir.File("config.json"));
        Assert.Empty(options.Channels);
        Assert.Empty(options.Drops.Games);
        Assert.True(options.Dashboard.Enabled);
        Assert.Equal([Priority.Drops, Priority.Streak, Priority.Order], options.Priority);
    }

    [Fact]
    public void Lists_are_replaced_not_appended_to()
    {
        // The binder appends to list initializers; MinerOptions must keep its lists empty by default
        var options = new MinerOptions();
        Assert.Empty(options.Priority);
        Assert.Empty(options.Channels);
        Assert.Empty(options.Drops.Games);
    }

    [Fact]
    public void Channel_settings_override_only_what_they_set()
    {
        var defaults = new ChannelSettings { ClaimBonus = false, Chat = ChatPresence.Never, Bet = new BetSettings { Percentage = 2 } };
        var merged = new ChannelSettings { Chat = ChatPresence.Always, Bet = new BetSettings { MaxPoints = 100 } }.MergeOver(defaults);

        Assert.False(merged.ClaimBonus);                // from defaults
        Assert.Equal(ChatPresence.Always, merged.Chat); // own value wins
        Assert.True(merged.Watch);                      // built-in default
        Assert.False(merged.MakePredictions);           // bets are off unless asked
        Assert.Equal(2, merged.Bet!.Percentage);        // bet fields merge one by one
        Assert.Equal(100, merged.Bet.MaxPoints);
        Assert.Equal(BetStrategy.Smart, merged.Bet.Strategy);
        Assert.Equal(BetDelayMode.FromEnd, merged.Bet.DelayMode);
    }

    [Fact]
    public void Config_store_reads_comments_and_keeps_non_latin_text()
    {
        using var dir = new TempDir();
        var file = dir.File("config.json");
        File.WriteAllText(file, """
            {
              // a comment
              "channels": [ { "login": "a" }, ],
              "drops": { "games": [ "原神" ] }
            }
            """);

        ConfigStore.Update(file, root => root["followers"] = true);

        var text = File.ReadAllText(file);
        Assert.Contains("原神", text);            // not \uXXXX escapes
        Assert.DoesNotContain("// a comment", text); // JSON can't keep comments
        Assert.EndsWith("\n", text);
        Assert.True(ConfigStore.Read(file)["followers"]!.GetValue<bool>());
        Assert.Contains("// a comment", File.ReadAllText(file + ".bak")); // the original is kept once
        Assert.False(File.Exists(file + ".tmp"));
    }

    [Fact]
    public void Config_store_creates_a_missing_file_and_its_folder()
    {
        using var dir = new TempDir();
        var file = Path.Combine(dir.Path, "accounts", "second", "config.json");
        ConfigStore.Update(file, root => root["channels"] = new JsonArray());
        Assert.NotNull(ConfigStore.Read(file)["channels"]);
        Assert.False(File.Exists(file + ".bak"));
    }

    [Fact]
    public void Dashboard_changes_touch_only_the_editable_sections()
    {
        var root = (JsonObject)JsonNode.Parse("""{ "channels": [], "dataDir": "data", "followers": true, "drops": { "games": ["x"] } }""")!;
        var changes = (JsonObject)JsonNode.Parse("""{ "channels": [ { "login": "new" } ], "dataDir": "C:/evil", "dashboard": { "host": "+" }, "drops": null }""")!;

        DashboardServer.ApplyConfigChanges(root, changes);

        Assert.Equal("new", root["channels"]![0]!["login"]!.GetValue<string>());
        Assert.Equal("data", root["dataDir"]!.GetValue<string>()); // not editable from the page
        Assert.False(root.ContainsKey("dashboard"));
        Assert.False(root.ContainsKey("drops"));                    // null removes a section
        Assert.True(root["followers"]!.GetValue<bool>());           // untouched when not sent
    }
}
