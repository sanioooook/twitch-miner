namespace TwitchMiner.Twitch;

public static class TwitchConstants
{
    public const string WebUrl = "https://www.twitch.tv";
    public const string GqlUrl = "https://gql.twitch.tv/gql";
    public const string PubSubUrl = "wss://pubsub-edge.twitch.tv/v1";
    public const string UsherUrl = "https://usher.ttvnw.net/api/channel/hls/{0}.m3u8";

    /// <summary>
    /// Android app client id. Its device-code login works, and unlike the Android TV client
    /// (ue6666qo983tsx6so1t0vnawi233wa, used by the Python miner) Twitch returns drops
    /// campaign data to it: for TV tokens ViewerDropsDashboard / DropCampaignDetails come back null.
    /// </summary>
    public const string ClientId = "kd1unb4b3q4t58fwlpcbzcbnm76a8fp";
    public const string ClientUrl = "https://www.twitch.tv";

    public const string AppUserAgent =
        "Dalvik/2.1.0 (Linux; U; Android 16; SM-S911B Build/TP1A.220624.014) tv.twitch.android.app/31.8.0/3108006";


    /// <summary>Stream tag id meaning "Drops enabled".</summary>
    public const string DropsTagId = "c2542d6d-cd10-4532-919b-3d19f30a768b";

    public const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

}

/// <summary>A persisted GQL query: Twitch only accepts known (operation, hash) pairs.</summary>
public sealed record GqlOperation(string Name, string Hash);

/// <summary>
/// Hashes change when Twitch ships a new web client. When an operation starts failing with
/// PersistedQueryNotFound, take the new hash from the browser's network tab (gql.twitch.tv requests).
/// </summary>
public static class GqlOperations
{
    public static readonly GqlOperation GetIdFromLogin = new("GetIDFromLogin", "94e82a7b1e3c21e186daa73ee2afc4b8f23bade1fbbff6fe8ac133f50a2f58ca");
    public static readonly GqlOperation ChannelFollows = new("ChannelFollows", "eecf815273d3d949e5cf0085cc5084cd8a1b5b7b6f7990cf43cb0beadf546907");
    public static readonly GqlOperation StreamInfo = new("VideoPlayerStreamInfoOverlayChannel", "198492e0857f6aedead9665c81c5a06d67b25b58034649687124083ff288597d");
    public static readonly GqlOperation PlaybackAccessToken = new("PlaybackAccessToken", "ed230aa1e33e07eebb8928504583da78a5173989fadfb1ac94be06a04f3cdbe9");
    public static readonly GqlOperation ChannelPointsContext = new("ChannelPointsContext", "374314de591e69925fce3ddc2bcf085796f56ebb8cad67a0daa3165c03adc345");
    public static readonly GqlOperation ClaimCommunityPoints = new("ClaimCommunityPoints", "46aaeebe02c99afdf4fc97c7c0cba964124bf6b0af229395f1f6d1feed05b3d0");
    public static readonly GqlOperation ClaimMoment = new("CommunityMomentCallout_Claim", "e2d67415aead910f7f9ceb45a77b750a1e1d9622c936d832328a0689e054db62");
    public static readonly GqlOperation JoinRaid = new("JoinRaid", "c6a332a86d1087fbbb1a8623aa01bd1313d2386e7c63be60fdb2d1901f01a4ae");

    // Drops (hashes as used by DevilXD/TwitchDropsMiner, 2026-10-28)
    public static readonly GqlOperation Inventory = new("Inventory", "8337eb8541b314040b0edde0c09c5c7a2783ba1960aa9edfbf3bac16d0fec404");
    public static readonly GqlOperation ViewerDropsDashboard = new("ViewerDropsDashboard", "c16bb890cc8ce7647a96ee69cd313d423a378a3dedadf630a1017cde18975feb");
    public static readonly GqlOperation DropCampaignDetails = new("DropCampaignDetails", "039277bf98f3130929262cc7c6efd9c141ca3749cb6dca442fc8ead9a53f77c1");
    public static readonly GqlOperation AvailableDrops = new("DropsHighlightService_AvailableDrops", "782dad0f032942260171d2d80a654f88bdd0c5a9dddc392e9bc92218a0f42d20");
    public static readonly GqlOperation ClaimDropRewards = new("DropsPage_ClaimDropRewards", "a455deea71bdc9015b78eb49f4acfbce8baa7ccbedd28e549bb025bd0f751930");
    /// <summary>Live streams of a game (the category page).</summary>
    public static readonly GqlOperation GameDirectory = new("DirectoryPage_Game", "86bcceb4e8b1a51256ff8eed8bd8aae4acacf80d737efe904f84f3aeadf8cafd");
    /// <summary>Game name → slug.</summary>
    public static readonly GqlOperation GameRedirect = new("DirectoryGameRedirect", "1f0300090caceec51f33c5e20647aceff9017f740f223c3c532ba6fa59f6b6cc");

    // Predictions / goals (later phase)
    public static readonly GqlOperation MakePrediction = new("MakePrediction", "b44682ecc88358817009f20e69d75081b1e58825bb40aa53d5dbadcc17c881d8");
}
