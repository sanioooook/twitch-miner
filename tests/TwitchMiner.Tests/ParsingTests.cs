using System.Text.Json.Nodes;
using TwitchMiner.Accounts;
using TwitchMiner.Chat;
using TwitchMiner.Config;
using TwitchMiner.Logging;
using TwitchMiner.PubSub;
using TwitchMiner.Twitch;
using TwitchMiner.Watching;

namespace TwitchMiner.Tests;

public class PlaylistTests
{
    private static readonly Uri Base = new("https://video.example/hls/master.m3u8?token=x");

    [Fact]
    public void The_lowest_bandwidth_variant_is_chosen()
    {
        const string master = """
            #EXTM3U
            #EXT-X-STREAM-INF:BANDWIDTH=6000000,RESOLUTION=1920x1080,CODECS="avc1.64002A,mp4a.40.2"
            https://cdn.example/1080p.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=230000,RESOLUTION=284x160
            160p.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=1400000,RESOLUTION=852x480
            480p.m3u8
            """;
        Assert.Equal(new Uri("https://video.example/hls/160p.m3u8"), M3u8.ParseLowestVariant(master, Base));
    }

    [Fact]
    public void No_variants_no_url() => Assert.Null(M3u8.ParseLowestVariant("#EXTM3U\n", Base));

    [Fact]
    public void Media_segments_are_read_in_order_and_tags_skipped()
    {
        const string media = "#EXTM3U\r\n#EXT-X-TARGETDURATION:2\r\n#EXT-X-PROGRAM-DATE-TIME:x\r\n#EXTINF:2.000,live\r\nseg1.ts\r\n"
                             + "#EXT-X-TWITCH-PREFETCH:prefetch.ts\r\n#EXTINF:2.000,live\r\nhttps://cdn.example/seg2.ts\r\nstray.ts\r\n";
        Assert.Equal(["https://video.example/hls/seg1.ts", "https://cdn.example/seg2.ts"],
            M3u8.ParseMediaSegments(media, Base).Select(u => u.ToString()));
    }
}

public class LoginTests
{
    private const string Token = "abcdefghij0123456789xyzw";

    [Theory]
    [InlineData("https://www.twitch.tv/passport-callback#access_token=" + Token + "&scope=chat%3Aread&token_type=bearer")]
    [InlineData("  " + Token + "  ")]
    [InlineData("access_token=" + Token)]
    public void A_token_is_taken_from_the_pasted_address_or_as_is(string input) =>
        Assert.Equal(Token, AuthService.ExtractToken(input));

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("https://www.twitch.tv/?error=access_denied")]
    [InlineData("abcdefghij 0123456789xyzw")]
    public void Anything_else_is_not_a_token(string input) => Assert.Null(AuthService.ExtractToken(input));
}

public class PubSubTests
{
    private static JsonNode Frame(string topic, string message) =>
        new JsonObject { ["type"] = "MESSAGE", ["data"] = new JsonObject { ["topic"] = topic, ["message"] = message } };

    [Fact]
    public void A_message_frame_splits_into_topic_id_and_payload()
    {
        var m = PubSubConnection.ParseMessage(Frame("community-points-user-v1.12345", """{ "type": "points-earned", "data": { "x": 1 } }"""))!;
        Assert.Equal("community-points-user-v1", m.TopicName);
        Assert.Equal("12345", m.TopicId);
        Assert.Equal("points-earned", m.Type);
        Assert.Equal(1, m.Data!["x"]!.GetValue<int>());
    }

    [Fact]
    public void Only_the_first_dot_splits_the_topic() =>
        Assert.Equal("a.b", PubSubConnection.ParseMessage(Frame("topic.a.b", "{}"))!.TopicId);

    [Theory]
    [InlineData("nodot", "{}")]
    [InlineData(".leadingdot", "{}")]
    [InlineData("topic.1", "{ not json")]
    public void Malformed_frames_are_dropped_not_thrown(string topic, string message) =>
        Assert.Null(PubSubConnection.ParseMessage(Frame(topic, message)));

    [Fact]
    public void A_frame_without_data_is_dropped() =>
        Assert.Null(PubSubConnection.ParseMessage(new JsonObject { ["type"] = "MESSAGE" }));
}

public class ChatTests
{
    [Theory]
    [InlineData("hey @me_bot how are you", true)]
    [InlineData("ME_BOT!", true)]
    [InlineData("me_bot_fan says hi", false)] // a longer name is not a mention
    [InlineData("not_me_bot", false)]
    [InlineData("nothing here", false)]
    public void A_mention_is_the_login_as_a_whole_word(string text, bool mentioned) =>
        Assert.Equal(mentioned, IrcChat.ParseMention(":viewer!viewer@viewer.tmi.twitch.tv", "#streamer", ":" + text, "me_bot") is not null);

    [Fact]
    public void A_mention_says_who_where_and_what()
    {
        var m = IrcChat.ParseMention(":viewer!viewer@viewer.tmi.twitch.tv", "#streamer", ":hi me_bot", "me_bot")!.Value;
        Assert.Equal(("viewer", "streamer", "hi me_bot"), m);
    }

    [Fact]
    public void Own_messages_are_not_mentions() =>
        Assert.Null(IrcChat.ParseMention(":Me_Bot!me_bot@me_bot.tmi.twitch.tv", "#streamer", ":me_bot here", "me_bot"));

    [Theory]
    [InlineData(ChatPresence.Always, true, true)]
    [InlineData(ChatPresence.Always, false, true)]
    [InlineData(ChatPresence.Online, true, true)]
    [InlineData(ChatPresence.Online, false, false)]
    [InlineData(ChatPresence.Offline, false, true)]
    [InlineData(ChatPresence.Offline, true, false)]
    [InlineData(ChatPresence.Never, true, false)]
    public void Chat_is_joined_by_the_channels_setting(ChatPresence presence, bool online, bool joined) =>
        Assert.Equal(joined, IrcChat.Wanted(Make.Channel("x", online: online, settings: new ChannelSettings { Chat = presence })));
}

public class ConsoleTests
{
    [Fact]
    public void Long_lines_wrap_at_spaces_and_lose_nothing()
    {
        var text = "A new version is out: v0.1.5-beta (https://github.com/sanioooook/twitch-miner/releases/tag/v0.1.5-beta). "
                   + "This build is from source: get the new code (git pull) and build it again";
        var pieces = PrettyConsoleLoggerProvider.Wrap(text, 60);
        Assert.True(pieces.Count > 2);
        Assert.All(pieces, p => Assert.True(PrettyConsoleLoggerProvider.DisplayWidth(p) <= 60, p));
        Assert.Equal(text.Replace(" ", ""), string.Concat(pieces).Replace(" ", ""));
        Assert.StartsWith("A new version is out: v0.1.5-beta", pieces[0]);
    }

    [Fact]
    public void A_word_longer_than_the_line_is_split()
    {
        var pieces = PrettyConsoleLoggerProvider.Wrap(new string('a', 130), 50);
        Assert.Equal([50, 50, 30], pieces.Select(p => p.Length));
    }

    [Theory]
    [InlineData(0)]    // redirected output: no limit
    [InlineData(15)]   // too narrow to wrap sensibly
    [InlineData(500)]  // fits
    public void Lines_are_left_alone_when_there_is_no_need_to_wrap(int room) =>
        Assert.Equal([new string('a', 200)], PrettyConsoleLoggerProvider.Wrap(new string('a', 200), room));

    [Fact]
    public void Wide_characters_take_two_columns()
    {
        Assert.Equal(4, PrettyConsoleLoggerProvider.DisplayWidth("原神"));
        Assert.Equal(4, PrettyConsoleLoggerProvider.DisplayWidth("abcd"));
        Assert.All(PrettyConsoleLoggerProvider.Wrap(new string('原', 100), 41),
            p => Assert.True(PrettyConsoleLoggerProvider.DisplayWidth(p) <= 41));
    }

    [Theory]
    [InlineData("TwitchMiner.Twitch.AuthService", "Login")]
    [InlineData("TwitchMiner.Drops.DropsClaimer", "Drops")]
    [InlineData("TwitchMiner.Something.VeryLongClassName", "VeryLong")]
    [InlineData("Short", "Short")]
    public void Areas_have_short_names(string category, string area) =>
        Assert.Equal(area, PrettyConsoleLoggerProvider.Area(category));

    [Fact]
    public void Event_colors_follow_the_emoji()
    {
        Assert.NotEqual("", PrettyConsoleLoggerProvider.EventColor("🥳 x is live"));
        Assert.NotEqual(PrettyConsoleLoggerProvider.EventColor("🥳 x"), PrettyConsoleLoggerProvider.EventColor("😴 x"));
        Assert.Equal("", PrettyConsoleLoggerProvider.EventColor("plain text"));
    }

    [Fact]
    public void Account_tags_split_the_logger_category()
    {
        var category = AccountTags.Category("second", "TwitchMiner.Mining.WatchLoop");
        Assert.Equal(("second", "TwitchMiner.Mining.WatchLoop"), AccountTags.Split(category));
        Assert.Equal((null, "Plain.Category"), AccountTags.Split("Plain.Category"));
    }

    [Fact]
    public void A_request_timeout_is_retried_but_a_shutdown_is_not()
    {
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        Assert.True(Twitch.GqlClient.IsTransient(new TaskCanceledException("HttpClient.Timeout"), CancellationToken.None));
        Assert.True(Twitch.GqlClient.IsTransient(new HttpRequestException("no route"), CancellationToken.None));
        Assert.False(Twitch.GqlClient.IsTransient(new TaskCanceledException(), stopped.Token));
        Assert.False(Twitch.GqlClient.IsTransient(new InvalidOperationException(), CancellationToken.None));
    }
}
