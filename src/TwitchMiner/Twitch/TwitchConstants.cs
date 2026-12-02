namespace TwitchMiner.Twitch;

public static class TwitchConstants
{
    public const string WebUrl = "https://www.twitch.tv";
    public const string GqlUrl = "https://gql.twitch.tv/gql";
    public const string PubSubUrl = "wss://pubsub-edge.twitch.tv/v1";
    public const string UsherUrl = "https://usher.ttvnw.net/api/channel/hls/{0}.m3u8";

    /// <summary>Android TV client id: the only one whose device-code login gives a token GQL accepts.</summary>
    public const string ClientId = "ue6666qo983tsx6so1t0vnawi233wa";

    /// <summary>Fallback when the build id can't be scraped from twitch.tv.</summary>
    public const string DefaultClientVersion = "ef928475-9403-42f2-8a34-55784bd08e16";

    /// <summary>Stream tag id meaning "Drops enabled".</summary>
    public const string DropsTagId = "c2542d6d-cd10-4532-919b-3d19f30a768b";

    public const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    public const string TvUserAgent =
        "Mozilla/5.0 (Linux; Android 7.1; Smart Box C1) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/108.0.0.0 Safari/537.36";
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
    public static readonly GqlOperation ChannelPointsContext = new("ChannelPointsContext", "7fe050e3761eb2cf258d70ee1a21cbd76fa8cf3d7e7b12fc437e7029d446b5e3");
    public static readonly GqlOperation ClaimCommunityPoints = new("ClaimCommunityPoints", "46aaeebe02c99afdf4fc97c7c0cba964124bf6b0af229395f1f6d1feed05b3d0");
    public static readonly GqlOperation ClaimMoment = new("CommunityMomentCallout_Claim", "e2d67415aead910f7f9ceb45a77b750a1e1d9622c936d832328a0689e054db62");
    public static readonly GqlOperation JoinRaid = new("JoinRaid", "c6a332a86d1087fbbb1a8623aa01bd1313d2386e7c63be60fdb2d1901f01a4ae");

    // Drops
    public static readonly GqlOperation Inventory = new("Inventory", "d86775d0ef16a63a33ad52e80eaff963b2d5b72fada7c991504a57496e1d8e4b");
    public static readonly GqlOperation ViewerDropsDashboard = new("ViewerDropsDashboard", "5a4da2ab3d5b47c9f9ce864e727b2cb346af1e3ea8b897fe8f704a97ff017619");
    public static readonly GqlOperation DropCampaignDetails = new("DropCampaignDetails", "039277bf98f3130929262cc7c6efd9c141ca3749cb6dca442fc8ead9a53f77c1");
    public static readonly GqlOperation AvailableDrops = new("DropsHighlightService_AvailableDrops", "9a62a09bce5b53e26e64a671e530bc599cb6aab1e5ba3cbd5d85966d3940716f");
    public static readonly GqlOperation ClaimDropRewards = new("DropsPage_ClaimDropRewards", "a455deea71bdc9015b78eb49f4acfbce8baa7ccbedd28e549bb025bd0f751930");

    // Predictions / goals (later phase)
    public static readonly GqlOperation MakePrediction = new("MakePrediction", "b44682ecc88358817009f20e69d75081b1e58825bb40aa53d5dbadcc17c881d8");
}
