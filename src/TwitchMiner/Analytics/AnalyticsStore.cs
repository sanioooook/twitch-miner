using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using TwitchMiner.Config;
using TwitchMiner.Mining;
using TwitchMiner.Twitch;

namespace TwitchMiner.Analytics;

/// <summary>One point of a channel's balance chart.</summary>
public readonly record struct PointSample(long Time, int Balance, string Reason);

/// <summary>A marker on the chart: watch streak, prediction made, won, lost...</summary>
public readonly record struct Annotation(long Time, string Type, string Text);

/// <summary>A bet marker. Type is PREDICTION_MADE (Points = stake), WIN, LOSE or REFUND (Points = the change of the balance).</summary>
public sealed record BetRecord(long Time, string Type, int Points, string? Id, string? Strategy);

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

    /// <summary>A bet or its result: a marker like any other, plus the numbers for the bet results and limits:
    /// "n" = points (staked, or gained/lost), "id" = prediction, "s" = strategy.</summary>
    public void AnnotateBet(Channel channel, string type, string text, string predictionId, int points, BetStrategy? strategy) =>
        Append(channel.Login, new JsonObject
        {
            ["x"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ["a"] = type,
            ["t"] = text,
            ["n"] = points,
            ["id"] = predictionId,
            ["s"] = strategy?.ToString(),
        });

    /// <summary>Every bet marker of a channel, oldest first. Lines from before v0.2.0 (and imported ones) have no
    /// numbers: the points are read from the text, id and strategy stay null.</summary>
    public List<BetRecord> ReadBets(string login)
    {
        var bets = new List<BetRecord>();
        foreach (var line in ReadLines(login))
        {
            if (!line.Contains("\"a\":", StringComparison.Ordinal))
                continue; // points samples are most of the file: don't parse them
            JsonNode? node;
            try { node = JsonNode.Parse(line); }
            catch (System.Text.Json.JsonException) { continue; }
            var type = node?["a"]?.GetValue<string>();
            if (type is not ("PREDICTION_MADE" or "WIN" or "LOSE" or "REFUND"))
                continue;
            if ((node!["n"]?.GetValue<int>() ?? PointsInText(node["t"]?.GetValue<string>())) is not { } points)
                continue;
            bets.Add(new BetRecord(node["x"]?.GetValue<long>() ?? 0, type, points,
                node["id"]?.GetValue<string>(), node["s"]?.GetValue<string>()));
        }
        bets.Sort((a, b) => a.Time.CompareTo(b.Time));
        return bets;
    }

    /// <summary>"-17,763: title" → -17763; "5,167 on ..." → 5167.</summary>
    internal static int? PointsInText(string? text)
    {
        var end = 0;
        while (end < (text?.Length ?? 0) && (char.IsAsciiDigit(text![end]) || text[end] is ',' or '+' or '-'))
            end++;
        return int.TryParse(text?[..end], System.Globalization.NumberStyles.AllowLeadingSign | System.Globalization.NumberStyles.AllowThousands,
            System.Globalization.CultureInfo.InvariantCulture, out var points) ? points : null;
    }

    private string[] ReadLines(string login)
    {
        var file = FileOf(login);
        if (!File.Exists(file))
            return [];
        lock (_locks.GetOrAdd(login.ToLowerInvariant(), _ => new Lock()))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }
    }

    /// <summary>Reads a channel's history since <paramref name="since"/>; First = time of the oldest record (0 if none).</summary>
    public (List<PointSample> Series, List<Annotation> Annotations, long First) Read(string login, DateTimeOffset since)
    {
        var series = new List<PointSample>();
        var annotations = new List<Annotation>();
        var from = since.ToUnixTimeMilliseconds();
        long first = 0;
        foreach (var line in ReadLines(login))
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
