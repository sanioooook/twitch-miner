using TwitchMiner.Config;
using TwitchMiner.Mining;

namespace TwitchMiner.Tests;

public class WatchSelectionTests
{
    private static readonly DateTimeOffset Now = Make.Now;

    private static List<string> Select(IReadOnlyCollection<Channel> all, Priority[] priorities, bool hunting = false, Channel? target = null) =>
        WatchLoop.Select(all, priorities, hunting, target, Now).Select(c => c.Login).ToList();

    private static Channel Watched(Channel c, double minutes)
    {
        c.MinutesWatched = minutes;
        return c;
    }

    [Fact]
    public void At_most_two_channels_in_list_order()
    {
        var all = new[] { Make.Channel("a", 0, online: true), Make.Channel("b", 1, online: true), Make.Channel("c", 2, online: true) };
        Assert.Equal(["a", "b"], Select(all, [Priority.Order]));
    }

    [Fact]
    public void Offline_and_just_started_channels_are_skipped()
    {
        var all = new[]
        {
            Make.Channel("offline", 0),
            Make.Channel("fresh", 1, online: true, onlineAt: Now.AddSeconds(-10)), // API may not know the stream yet
            Make.Channel("live", 2, online: true),
        };
        Assert.Equal(["live"], Select(all, [Priority.Order]));
    }

    [Fact]
    public void Channels_with_watch_off_or_found_by_the_drops_hunter_are_not_taken_by_order()
    {
        var noWatch = Make.Channel("nowatch", 0, online: true, settings: new ChannelSettings { Watch = false });
        var hunted = Make.Channel("hunted", 1, online: true);
        hunted.Source = ChannelSource.Drops;
        Assert.Empty(Select([noWatch, hunted], [Priority.Order]));
    }

    [Fact]
    public void Streak_takes_a_channel_that_still_misses_its_streak_first()
    {
        var done = Make.Channel("done", 0, online: true);
        done.AddHistory("WATCH_STREAK", 450);
        var missing = Make.Channel("missing", 1, online: true);
        var watchedLong = Watched(Make.Channel("long", 2, online: true), 10); // watched 7+ min: streak would have come
        Assert.Equal(["missing", "done"], Select([done, missing, watchedLong], [Priority.Streak, Priority.Order]));
    }

    [Fact]
    public void Streak_ignores_a_restart_within_30_minutes()
    {
        var restarted = Make.Channel("restarted", 0, online: true);
        restarted.SetOffline(Now.AddMinutes(-5));
        restarted.SetOnline(Now.AddMinutes(-2)); // back after 3 min: same "stream" for the streak
        var fresh = Make.Channel("fresh", 1, online: true);
        Assert.Equal(["fresh"], Select([restarted, fresh], [Priority.Streak]));
    }

    [Fact]
    public void Streak_is_off_when_the_channel_disables_it()
    {
        var off = Make.Channel("off", 0, online: true, settings: new ChannelSettings { WatchStreak = false });
        Assert.Empty(Select([off], [Priority.Streak]));
    }

    [Fact]
    public void Drops_with_hunting_takes_only_the_hunters_live_target()
    {
        var target = Make.Channel("target", 5, online: true);
        target.Source = ChannelSource.Drops;
        var own = Make.Channel("own", 0, online: true);
        Assert.Equal(["target", "own"], Select([own, target], [Priority.Drops, Priority.Order], hunting: true, target: target));

        target.SetOffline();
        Assert.Equal(["own"], Select([own, target], [Priority.Drops, Priority.Order], hunting: true, target: target));
    }

    [Fact]
    public void Drops_without_hunting_takes_one_own_channel_with_drops()
    {
        var a = Make.Channel("a", 0, online: true);
        var b = Make.Channel("b", 1, online: true);
        var c = Make.Channel("c", 2, online: true);
        b.CampaignIds = ["camp"];
        c.CampaignIds = ["camp"];
        Assert.Equal(["b"], Select([a, b, c], [Priority.Drops]));
    }

    [Fact]
    public void Subscribed_prefers_the_bigger_multiplier()
    {
        var none = Make.Channel("none", 0, online: true);
        var small = Make.Channel("small", 1, online: true);
        var big = Make.Channel("big", 2, online: true);
        small.MultiplierFactor = 0.2;
        big.MultiplierFactor = 1.0;
        Assert.Equal(["big", "small"], Select([none, small, big], [Priority.Subscribed]));
    }

    [Fact]
    public void Points_rules_sort_by_balance()
    {
        var all = new[] { Make.Channel("mid", 0, online: true, points: 500), Make.Channel("low", 1, online: true, points: 10),
                          Make.Channel("high", 2, online: true, points: 9000) };
        Assert.Equal(["low", "mid"], Select(all, [Priority.PointsAscending]));
        Assert.Equal(["high", "mid"], Select(all, [Priority.PointsDescending]));
    }

    [Fact]
    public void A_channel_is_not_taken_twice_and_rules_fill_slots_in_order()
    {
        var a = Make.Channel("a", 0, online: true, points: 1);
        var b = Make.Channel("b", 1, online: true, points: 2);
        // a misses its streak, then Order would give a again: b fills the second slot
        b.AddHistory("WATCH_STREAK", 1);
        Assert.Equal(["a", "b"], Select([a, b], [Priority.Streak, Priority.Order]));
    }

    [Fact]
    public void Empty_priority_list_means_streak_drops_order()
    {
        var a = Make.Channel("a", 0, online: true);
        a.AddHistory("WATCH_STREAK", 1);
        var b = Make.Channel("b", 1, online: true);
        Assert.Equal(["b", "a"], Select([a, b], []));
    }
}

public class ChannelTests
{
    [Fact]
    public void Going_online_resets_the_stream_state()
    {
        var c = Make.Channel("x");
        Assert.True(c.SetOnline(Make.Now));
        Assert.False(c.SetOnline(Make.Now)); // already online
        Assert.True(c.WatchStreakMissing);
        Assert.Equal(Make.Now, c.OnlineAt);
    }

    [Fact]
    public void Going_offline_clears_the_broadcast_and_campaigns()
    {
        var c = Make.Channel("x", online: true);
        c.BroadcastId = "b";
        c.CampaignIds = ["camp"];
        Assert.True(c.SetOffline(Make.Now));
        Assert.False(c.SetOffline(Make.Now));
        Assert.Null(c.BroadcastId);
        Assert.Empty(c.CampaignIds);
    }

    [Fact]
    public void History_sums_points_per_reason_and_marks_the_streak()
    {
        var c = Make.Channel("x", online: true);
        c.AddHistory("WATCH", 10);
        c.AddHistory("WATCH", 12);
        c.AddHistory("WATCH_STREAK", 450);
        Assert.Equal((2, 22), c.History["WATCH"]);
        Assert.False(c.WatchStreakMissing);
    }

    [Fact]
    public void Has_drops_needs_claiming_on_being_live_and_a_campaign()
    {
        var c = Make.Channel("x", online: true);
        Assert.False(c.HasDrops);
        c.CampaignIds = ["camp"];
        Assert.True(c.HasDrops);
        c.Settings = new ChannelSettings { ClaimDrops = false }.MergeOver(new ChannelSettings());
        Assert.False(c.HasDrops);
    }

    [Fact]
    public void Registry_finds_by_id_and_login_and_keeps_list_order()
    {
        var registry = new ChannelRegistry();
        Assert.True(registry.TryAdd(Make.Channel("second", 1)));
        Assert.True(registry.TryAdd(Make.Channel("first", 0)));
        Assert.False(registry.TryAdd(Make.Channel("first", 0))); // same id
        Assert.Equal(["first", "second"], registry.All.Select(c => c.Login));
        Assert.Equal("second", registry.GetByLogin("SECOND")!.Login);
        Assert.Equal("first", registry.GetById("id-first")!.Login);
        Assert.Null(registry.GetById(null));
        Assert.True(registry.TryRemove("id-first", out _));
        Assert.Single(registry.All);
    }
}
