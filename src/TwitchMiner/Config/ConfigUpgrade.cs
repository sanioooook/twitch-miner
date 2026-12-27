using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using TwitchMiner.Dashboard;

namespace TwitchMiner.Config;

/// <summary>
/// Keeps old config files working when the format changes. The file carries <c>"version"</c> (no version = 1).
/// On start, a file older than <see cref="CurrentVersion"/> is rewritten by the <see cref="Steps"/> after a
/// copy is kept as <c>config.json.v{N}.bak</c>; every step says in the log what it changed. Keys the miner
/// doesn't know (typos, settings of a newer version) are reported, never removed.
/// </summary>
/// <remarks>
/// To rename or restructure a setting: bump <see cref="CurrentVersion"/>, add a step from the old version that
/// moves the value, update <see cref="ConfigSchema"/>, the example config and the starter config.
/// </remarks>
public static class ConfigUpgrade
{
    public const int CurrentVersion = 1;

    /// <summary>One upgrade: turns a file of version <c>From</c> into <c>From + 1</c>.</summary>
    public sealed record Step(int From, string Description, Action<JsonObject> Apply);

    /// <summary>All upgrades, oldest first. Example of a future one:
    /// <c>new(1, "\"claimBonus\" is now \"bonus\"", root => Rename(root, "defaults", "claimBonus", "bonus"))</c>.</summary>
    public static readonly IReadOnlyList<Step> Steps = [];

    /// <summary>The version a config says it has; files from before versioning are version 1.</summary>
    public static int VersionOf(JsonObject root) =>
        root["version"] is JsonValue v && v.TryGetValue<int>(out var n) ? n : 1;

    /// <summary>Applies the steps after the file's version; returns what each one did (empty = nothing to do).</summary>
    public static List<string> Migrate(JsonObject root, IReadOnlyList<Step> steps, int targetVersion)
    {
        var done = new List<string>();
        var version = VersionOf(root);
        foreach (var step in steps.Where(s => s.From >= version && s.From < targetVersion).OrderBy(s => s.From))
        {
            step.Apply(root);
            done.Add($"v{step.From} → v{step.From + 1}: {step.Description}");
        }
        if (version < targetVersion)
            root["version"] = targetVersion;
        return done;
    }

    /// <summary>
    /// Upgrades the file if it is older than this build and checks it for unknown keys. Returns what to log
    /// (the caller may not have a logger yet). A missing or unreadable file is left to the normal loading.
    /// </summary>
    public static List<(LogLevel Level, string Message)> Prepare(string file) =>
        Prepare(file, Steps, CurrentVersion);

    internal static List<(LogLevel Level, string Message)> Prepare(string file, IReadOnlyList<Step> steps, int targetVersion)
    {
        var messages = new List<(LogLevel, string)>();
        if (!File.Exists(file))
            return messages;
        JsonObject root;
        try
        {
            root = ConfigStore.Read(file);
        }
        catch (System.Text.Json.JsonException)
        {
            return messages; // the configuration loader reports broken JSON itself
        }

        var name = Path.GetFileName(file);
        var version = VersionOf(root);
        if (version > targetVersion)
            messages.Add((LogLevel.Warning, $"{name} is from a newer version of the miner (format v{version}, this one knows v{targetVersion}): " +
                                            "settings it added are ignored. Update the miner"));
        else if (version < targetVersion)
        {
            var backup = $"{file}.v{version}.bak";
            File.Copy(file, backup, overwrite: true);
            var done = new List<string>();
            ConfigStore.Update(file, r => done = Migrate(r, steps, targetVersion));
            root = ConfigStore.Read(file);
            messages.Add((LogLevel.Information, $"{name} was upgraded to format v{targetVersion} (the old file is kept as {Path.GetFileName(backup)})"));
            messages.AddRange(done.Select(d => (LogLevel.Information, "  " + d)));
        }

        var unknown = ConfigSchema.UnknownKeys(root);
        if (unknown.Count > 0)
            messages.Add((LogLevel.Warning, $"{name} has settings the miner doesn't know, they are ignored (a typo?): {string.Join(", ", unknown)}"));
        return messages;
    }

    /// <summary>Helper for steps: moves <paramref name="from"/> to <paramref name="to"/> inside the object at <paramref name="section"/>
    /// ("" = the root), keeping the value.</summary>
    public static void Rename(JsonObject root, string section, string from, string to)
    {
        var target = section.Length == 0 ? root : root[section] as JsonObject;
        if (target is null || !target.ContainsKey(from) || target.ContainsKey(to))
            return;
        var value = target[from];
        target.Remove(from);
        target[to] = value;
    }
}

/// <summary>
/// Every key the config can have, to point out typos. Kept by hand (Native AOT has no reflection);
/// a test checks it against <see cref="MinerOptions"/>.
/// </summary>
public static class ConfigSchema
{
    private static readonly string[] Bet =
        ["strategy", "percentage", "percentageGap", "maxPoints", "minimumPoints", "stealthMode", "delay", "delayMode",
         "filter.by", "filter.where", "filter.value", "dailyLossLimit", "pauseAfterLosses", "pauseHours"];

    private static readonly string[] Settings =
    [
        "watch", "claimBonus", "claimMoments", "followRaids", "watchStreak", "claimDrops", "makePredictions", "chat",
        .. Bet.Select(b => "bet." + b),
    ];

    /// <summary>Paths of every leaf setting; "[]" stands for the items of a list.</summary>
    public static readonly IReadOnlyList<string> Paths =
    [
        "version", "dataDir", "followers", "blacklist", "priority", "checkUpdates", "console.emoji",
        "channels[].login", "channels[].enabled", .. Settings.Select(s => "channels[].settings." + s),
        .. Settings.Select(s => "defaults." + s),
        "drops.games", "drops.requireLinkedAccount", "drops.directoryLimit",
        "dashboard.enabled", "dashboard.host", "dashboard.port",
        "accounts[].name", "accounts[].config", "accounts[].enabled",
        "notifications.language",
        "notifications.events.dropClaimed", "notifications.events.betResult", "notifications.events.betPlaced",
        "notifications.events.betLimit", "notifications.events.streamOnline", "notifications.events.chatMention",
        "notifications.events.loginNeeded", "notifications.events.updateAvailable",
        "notifications.telegram.token", "notifications.telegram.chatId",
        "notifications.discord.webhookUrl", "notifications.webhook.url",
    ];

    /// <summary>Sections whose content isn't checked (the .NET logging section has free-form category names).</summary>
    private static readonly string[] FreeForm = ["logging"];

    private static readonly HashSet<string> Leaves = Paths.Select(p => p.ToLowerInvariant()).ToHashSet();
    private static readonly HashSet<string> Containers = Paths
        .SelectMany(p => Enumerable.Range(1, p.Count(c => c == '.')).Select(n => string.Join('.', p.Split('.').Take(n))))
        .Select(p => p.ToLowerInvariant()).ToHashSet();

    /// <summary>Keys of <paramref name="root"/> that aren't settings, as paths like "channels[2].settings.wach".</summary>
    public static List<string> UnknownKeys(JsonObject root)
    {
        var unknown = new List<string>();
        Walk(root, "", "", unknown);
        return unknown;
    }

    private static void Walk(JsonObject obj, string schemaPath, string shownPath, List<string> unknown)
    {
        foreach (var (key, value) in obj)
        {
            var schema = (schemaPath.Length == 0 ? key : schemaPath + "." + key).ToLowerInvariant();
            var shown = shownPath.Length == 0 ? key : shownPath + "." + key;
            if (schemaPath.Length == 0 && FreeForm.Contains(schema))
                continue;
            if (Leaves.Contains(schema))
                continue;
            if (value is JsonObject child && Containers.Contains(schema))
                Walk(child, schema, shown, unknown);
            else if (value is JsonArray list && Containers.Contains(schema + "[]"))
            {
                for (var i = 0; i < list.Count; i++)
                    if (list[i] is JsonObject item)
                        Walk(item, schema + "[]", $"{shown}[{i}]", unknown);
            }
            else
                unknown.Add(shown);
        }
    }
}
