using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using TwitchMiner.Config;
using TwitchMiner.Dashboard;

namespace TwitchMiner.Tests;

public class ConfigUpgradeTests
{
    private static JsonObject Json(string text) => (JsonObject)JsonNode.Parse(text)!;

    /// <summary>Setting paths of MinerOptions by reflection, the way the binder sees them.</summary>
    private static IEnumerable<string> PathsOf(Type type, string prefix)
    {
        foreach (var p in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite))
        {
            var name = prefix + char.ToLowerInvariant(p.Name[0]) + p.Name[1..];
            var t = Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType;
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(List<>))
            {
                var item = t.GetGenericArguments()[0];
                if (item == typeof(string) || item.IsEnum)
                    yield return name;
                else
                    foreach (var sub in PathsOf(item, name + "[]."))
                        yield return sub;
            }
            else if (t.IsClass && t != typeof(string))
                foreach (var sub in PathsOf(t, name + "."))
                    yield return sub;
            else
                yield return name;
        }
    }

    [Fact]
    public void The_schema_lists_exactly_the_settings_of_MinerOptions()
    {
        var fromCode = PathsOf(typeof(MinerOptions), "").ToHashSet();
        var schema = ConfigSchema.Paths.Except(["version", "console.emoji"]).ToHashSet(); // read outside MinerOptions
        Assert.Empty(fromCode.Except(schema).Order());   // add these to ConfigSchema.Paths
        Assert.Empty(schema.Except(fromCode).Order());   // left over in ConfigSchema.Paths
    }

    [Fact]
    public void Typos_are_found_with_their_place()
    {
        var root = Json("""
            { "chanels": [], "followers": true,
              "channels": [ { "login": "a" }, { "login": "b", "settings": { "wach": false, "bet": { "percent": 5 } } } ],
              "defaults": { "Chat": "Never" },
              "Logging": { "LogLevel": { "Anything.Goes": "Debug" } },
              "console": { "emoji": false, "colors": true } }
            """);
        Assert.Equal(["chanels", "channels[1].settings.wach", "channels[1].settings.bet.percent", "console.colors"],
            ConfigSchema.UnknownKeys(root));
    }

    [Fact]
    public void The_shipped_configs_have_no_unknown_keys()
    {
        Assert.Empty(ConfigSchema.UnknownKeys(ConfigStore.Read(Repo.File("src/TwitchMiner/config.example.json"))));
        using var dir = new TempDir();
        File.WriteAllText(dir.File("config.json"), Program.StarterConfig);
        Assert.Empty(ConfigSchema.UnknownKeys(ConfigStore.Read(dir.File("config.json"))));
        Assert.Equal(ConfigUpgrade.CurrentVersion, ConfigUpgrade.VersionOf(ConfigStore.Read(dir.File("config.json"))));
    }

    private static readonly ConfigUpgrade.Step[] FakeSteps =
    [
        new(1, "\"claimBonus\" is now \"bonus\"", root => ConfigUpgrade.Rename(root, "defaults", "claimBonus", "bonus")),
        new(2, "\"followers\" moved into \"follow.enabled\"", root =>
        {
            if (root["followers"] is { } f) { root.Remove("followers"); root["follow"] = new JsonObject { ["enabled"] = f.DeepClone() }; }
        }),
    ];

    [Fact]
    public void Old_files_go_through_every_later_step()
    {
        var root = Json("""{ "followers": true, "defaults": { "claimBonus": false } }"""); // no version = 1
        var done = ConfigUpgrade.Migrate(root, FakeSteps, targetVersion: 3);
        Assert.Equal(2, done.Count);
        Assert.False(root["defaults"]!["bonus"]!.GetValue<bool>());
        Assert.True(root["follow"]!["enabled"]!.GetValue<bool>());
        Assert.Equal(3, ConfigUpgrade.VersionOf(root));

        var v2 = Json("""{ "version": 2, "followers": false, "defaults": { "claimBonus": false } }""");
        Assert.Single(ConfigUpgrade.Migrate(v2, FakeSteps, targetVersion: 3));
        Assert.NotNull(v2["defaults"]!["claimBonus"]); // step 1 was not for it
    }

    [Fact]
    public void Upgrading_a_file_keeps_a_backup_and_says_what_changed()
    {
        using var dir = new TempDir();
        var file = dir.File("config.json");
        File.WriteAllText(file, """{ "channels": [], "defaults": { "claimBonus": false } } // mine""");

        var log = ConfigUpgrade.Prepare(file, FakeSteps[..1], targetVersion: 2);

        Assert.Contains("// mine", File.ReadAllText(file + ".v1.bak"));
        Assert.Equal(2, ConfigUpgrade.VersionOf(ConfigStore.Read(file)));
        Assert.Contains(log, m => m.Message.Contains("claimBonus"));
        Assert.Contains(log, m => m.Level == LogLevel.Warning && m.Message.Contains("defaults.bonus")); // not a known key in this fake
    }

    [Fact]
    public void A_current_file_is_not_touched()
    {
        using var dir = new TempDir();
        var file = dir.File("config.json");
        const string text = """
            {
              // my comment stays
              "version": 1,
              "channels": [ { "login": "a" } ]
            }
            """;
        File.WriteAllText(file, text);
        Assert.Empty(ConfigUpgrade.Prepare(file));
        Assert.Equal(text, File.ReadAllText(file));
        Assert.Empty(Directory.GetFiles(dir.Path, "*.bak"));
    }

    [Fact]
    public void A_file_from_a_newer_miner_gets_a_warning_and_stays_as_it_is()
    {
        using var dir = new TempDir();
        var file = dir.File("config.json");
        File.WriteAllText(file, """{ "version": 99, "channels": [] }""");
        var log = ConfigUpgrade.Prepare(file);
        Assert.Contains(log, m => m.Level == LogLevel.Warning && m.Message.Contains("newer version"));
        Assert.Contains("99", File.ReadAllText(file));
    }

    [Fact]
    public void Rename_leaves_existing_values_alone()
    {
        var root = Json("""{ "a": { "old": 1, "new": 2 } }""");
        ConfigUpgrade.Rename(root, "a", "old", "new");
        Assert.Equal(2, root["a"]!["new"]!.GetValue<int>());
        Assert.Equal(1, root["a"]!["old"]!.GetValue<int>());
    }
}
