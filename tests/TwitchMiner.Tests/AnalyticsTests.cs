using Microsoft.Extensions.Logging.Abstractions;
using TwitchMiner.Analytics;
using TwitchMiner.Twitch;

namespace TwitchMiner.Tests;

public class AnalyticsTests
{
    private static AnalyticsStore Store(TempDir dir) => new(new MinerPaths(dir.Path), NullLogger<AnalyticsStore>.Instance);

    private static string HistoryFile(TempDir dir, string login)
    {
        Directory.CreateDirectory(Path.Combine(dir.Path, "analytics"));
        return Path.Combine(dir.Path, "analytics", login + ".jsonl");
    }

    [Fact]
    public void Points_and_marks_are_written_and_read_back()
    {
        using var dir = new TempDir();
        var store = Store(dir);
        var channel = Make.Channel("Streamer", points: 120);

        store.RecordPoints(channel, "WATCH_STREAK");
        store.Annotate(channel, "WIN", "+500: who wins?");

        var (series, marks, first) = store.Read("streamer", DateTimeOffset.MinValue);
        var point = Assert.Single(series);
        Assert.Equal(120, point.Balance);
        Assert.Equal("Watch Streak", point.Reason);
        var mark = Assert.Single(marks);
        Assert.Equal(("WIN", "+500: who wins?"), (mark.Type, mark.Text));
        Assert.Equal(point.Time, first);
        Assert.Equal(["streamer"], store.KnownLogins()); // file names are lower case
    }

    [Fact]
    public void Read_filters_by_time_but_reports_the_oldest_record()
    {
        using var dir = new TempDir();
        File.WriteAllText(HistoryFile(dir, "x"), """
            {"x":1000,"y":10,"z":"Watch"}
            {"x":5000,"y":20,"z":"Watch"}
            {"x":9000,"a":"WIN","t":"+5"}

            """);

        var (series, marks, first) = Store(dir).Read("x", DateTimeOffset.FromUnixTimeMilliseconds(4000));

        Assert.Equal([5000L], series.Select(s => s.Time));
        Assert.Single(marks);
        Assert.Equal(1000, first);
    }

    [Fact]
    public void Broken_lines_are_skipped()
    {
        using var dir = new TempDir();
        File.WriteAllText(HistoryFile(dir, "x"), "{\"x\":1000,\"y\":10,\"z\":\"Watch\"}\n{not json\n{\"x\":2000,\"y\":11,\"z\":\"Claim\"}\n");
        Assert.Equal(2, Store(dir).Read("x", DateTimeOffset.MinValue).Series.Count);
    }

    [Fact]
    public void A_channel_without_history_is_empty()
    {
        using var dir = new TempDir();
        var (series, marks, first) = Store(dir).Read("nobody", DateTimeOffset.MinValue);
        Assert.Empty(series);
        Assert.Empty(marks);
        Assert.Equal(0, first);
        Assert.Empty(Store(dir).KnownLogins());
    }

    [Theory]
    [InlineData("WATCH", "Watch")]
    [InlineData("WATCH_STREAK", "Watch Streak")]
    [InlineData("Spent", "Spent")]
    public void Reasons_are_labelled_like_the_python_miner(string reason, string label) =>
        Assert.Equal(label, AnalyticsStore.Pretty(reason));
}
