using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using TwitchMiner.Mining;
using TwitchMiner.Twitch;

namespace TwitchMiner.Analytics;

/// <summary>One point of a channel's balance chart.</summary>
public readonly record struct PointSample(long Time, int Balance, string Reason);

/// <summary>A marker on the chart: watch streak, prediction made, won, lost...</summary>
public readonly record struct Annotation(long Time, string Type, string Text);

/// <summary>
/// Points history per channel for the dashboard, in <c>data/analytics/{login}.jsonl</c>: one JSON object
/// per line, appended as things happen. Samples are <c>{"x":ms,"y":balance,"z":"Watch"}</c> (the same keys
/// as the Python miner's analytics files, so its history imports 1:1), markers are
/// <c>{"x":ms,"a":"WIN","t":"text"}</c>.
/// </summary>
public sealed class AnalyticsStore(MinerPaths paths, ILogger<AnalyticsStore> logger)
{
    private readonly ConcurrentDictionary<string, Lock> _locks = new();

    private string Dir => Path.Combine(paths.DataDir, "analytics");

    private string FileOf(string login) => Path.Combine(Dir, $"{login.ToLowerInvariant()}.jsonl");

    /// <summary>Records the channel's current balance, e.g. after "WATCH" or "CLAIM".</summary>
    public void RecordPoints(Channel channel, string reason) =>
        Append(channel.Login, new JsonObject
        {
            ["x"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ["y"] = channel.Points,
            ["z"] = Pretty(reason),
        });

    public void Annotate(Channel channel, string type, string text) =>
        Append(channel.Login, new JsonObject
        {
            ["x"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ["a"] = type,
            ["t"] = text,
        });

    /// <summary>Reads a channel's history since <paramref name="since"/>; First = time of the oldest record (0 if none).</summary>
    public (List<PointSample> Series, List<Annotation> Annotations, long First) Read(string login, DateTimeOffset since)
    {
        var series = new List<PointSample>();
        var annotations = new List<Annotation>();
        var file = FileOf(login);
        if (!File.Exists(file))
            return (series, annotations, 0);

        var from = since.ToUnixTimeMilliseconds();
        long first = 0;
        string[] lines;
        lock (_locks.GetOrAdd(login.ToLowerInvariant(), _ => new Lock()))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }
        foreach (var line in lines)
        {
            JsonNode? node;
            try { node = JsonNode.Parse(line); }
            catch (System.Text.Json.JsonException) { continue; }
            var x = node?["x"]?.GetValue<long>() ?? 0;
            if (x > 0 && (first == 0 || x < first))
                first = x;
            if (x < from)
                continue;
            if (node?["a"] is { } type)
                annotations.Add(new Annotation(x, type.GetValue<string>(), node["t"]?.GetValue<string>() ?? ""));
            else if (node?["y"] is { } y)
                series.Add(new PointSample(x, y.GetValue<int>(), node["z"]?.GetValue<string>() ?? ""));
        }
        return (series, annotations, first);
    }

    /// <summary>Logins that have a history file, for channels no longer mined.</summary>
    public IEnumerable<string> KnownLogins() =>
        Directory.Exists(Dir)
            ? Directory.EnumerateFiles(Dir, "*.jsonl").Select(f => Path.GetFileNameWithoutExtension(f))
            : [];

    private void Append(string login, JsonObject entry)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            lock (_locks.GetOrAdd(login.ToLowerInvariant(), _ => new Lock()))
                File.AppendAllText(FileOf(login), entry.ToJsonString() + "\n", Encoding.UTF8);
        }
        catch (IOException ex)
        {
            logger.LogDebug("Analytics write failed for {Login}: {Message}", login, ex.Message);
        }
    }

    /// <summary>WATCH_STREAK → "Watch Streak" (as the Python miner labels it).</summary>
    internal static string Pretty(string reason) =>
        string.Join(' ', reason.Split('_', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.Length == 0 ? w : char.ToUpperInvariant(w[0]) + w[1..].ToLowerInvariant()));
}
