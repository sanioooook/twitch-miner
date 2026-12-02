using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.Logging;
using TwitchMiner.Mining;
using TwitchMiner.Twitch;

namespace TwitchMiner.Watching;

/// <summary>
/// Pretends to play the watched streams. Since 2026-10 Twitch credits Drops progress only while
/// the stream's media segments are being requested, like a real player does. For every watched
/// stream this polls the lowest quality media playlist every few seconds and sends a HEAD request
/// for each new segment, so no video is actually downloaded (a few KB per minute).
/// </summary>
public sealed class HlsPlayback(HttpClient http, TwitchApi api, ILogger<HlsPlayback> logger)
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan PlaylistMaxAge = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan ResolveRetry = TimeSpan.FromSeconds(30);
    private const int SeenLimit = 256;
    private const int MaxSegmentsPerPoll = 30;
    private const int StallThreshold = 5;

    private readonly ConcurrentDictionary<string, StreamState> _states = new();
    private volatile Channel[] _watched = [];

    /// <summary>Sets the channels being "played". Others stop being polled.</summary>
    public void SetWatched(IReadOnlyCollection<Channel> channels)
    {
        _watched = [.. channels];
        foreach (var login in _states.Keys)
            if (channels.All(c => c.Login != login))
                _states.TryRemove(login, out _);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var watched = _watched;
            await Task.WhenAll(watched.Select(c => PollSafeAsync(c, ct)));
            await Task.Delay(PollInterval + TimeSpan.FromMilliseconds(Random.Shared.Next(-1000, 1000)), ct);
        }
    }

    /// <summary>True if segments of this channel are being fetched fine.</summary>
    public bool IsHealthy(Channel channel) =>
        _states.TryGetValue(channel.Login, out var s) && s.Failures == 0 && s.SegmentsRequested > 0;

    private async Task PollSafeAsync(Channel channel, CancellationToken ct)
    {
        var state = _states.GetOrAdd(channel.Login, _ => new StreamState());
        if (state.BroadcastId != channel.BroadcastId)
        {
            // New broadcast: new playlist and segments
            state.Reset();
            state.BroadcastId = channel.BroadcastId;
        }

        bool ok;
        try
        {
            ok = await PollAsync(channel, state, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogDebug("HLS {Login}: {Message}", channel.Login, ex.Message);
            ok = false;
        }

        if (ok)
        {
            if (state.Stalled)
                logger.LogInformation("Playback of {Login} recovered", channel.Login);
            state.Failures = 0;
            state.Stalled = false;
        }
        else if (++state.Failures >= StallThreshold && !state.Stalled)
        {
            state.Stalled = true;
            logger.LogWarning("Can't fetch stream segments of {Login}, drops progress may not count", channel.Login);
        }
    }

    private async Task<bool> PollAsync(Channel channel, StreamState state, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if ((state.MediaPlaylistUrl is null || now - state.ResolvedAt > PlaylistMaxAge) && now >= state.NextResolve)
            await ResolveAsync(channel.Login, state, ct); // on failure keep the old URL until it expires
        if (state.MediaPlaylistUrl is null)
            return false;

        using var response = await http.GetAsync(state.MediaPlaylistUrl, ct);
        if (IsExpired(response.StatusCode))
        {
            state.MediaPlaylistUrl = null;
            state.NextResolve = DateTimeOffset.MinValue;
            return false;
        }
        if (!response.IsSuccessStatusCode)
            return false;

        var segments = M3u8.ParseMediaSegments(await response.Content.ReadAsStringAsync(ct), response.RequestMessage!.RequestUri!);
        if (segments.Count == 0)
            return false;

        var fresh = segments.Where(s => !state.Seen.Contains(s)).ToList();
        // On the first poll only the latest segments are "played"
        foreach (var old in fresh.SkipLast(MaxSegmentsPerPoll))
            state.MarkSeen(old, SeenLimit);
        foreach (var segment in fresh.TakeLast(MaxSegmentsPerPoll))
        {
            using var head = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, segment), ct);
            if (IsExpired(head.StatusCode))
            {
                state.MediaPlaylistUrl = null;
                state.NextResolve = DateTimeOffset.MinValue;
                return false;
            }
            if (!head.IsSuccessStatusCode)
                return false;
            state.MarkSeen(segment, SeenLimit);
            state.SegmentsRequested++;
        }
        logger.LogTrace("HLS {Login}: {New} new segments, {Total} total", channel.Login, fresh.Count, state.SegmentsRequested);
        return true;
    }

    private async Task ResolveAsync(string login, StreamState state, CancellationToken ct)
    {
        state.NextResolve = DateTimeOffset.UtcNow + ResolveRetry;
        var token = await api.GetPlaybackTokenAsync(login, ct);
        if (token is null)
            return;

        var url = string.Format(TwitchConstants.UsherUrl, login)
                  + $"?sig={Uri.EscapeDataString(token.Value.Signature)}&token={Uri.EscapeDataString(token.Value.Value)}"
                  + "&allow_source=true&fast_bread=true&player_backend=mediaplayer&playlist_include_framerate=true"
                  + $"&p={Random.Shared.Next(1_000_000, 9_999_999)}";
        using var response = await http.GetAsync(url, ct);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogDebug("Master playlist of {Login}: HTTP {Status}", login, (int)response.StatusCode);
            return;
        }
        var media = M3u8.ParseLowestVariant(await response.Content.ReadAsStringAsync(ct), response.RequestMessage!.RequestUri!);
        if (media is null)
            return;
        state.MediaPlaylistUrl = media;
        state.ResolvedAt = DateTimeOffset.UtcNow;
    }

    private static bool IsExpired(HttpStatusCode status) =>
        status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone;

    private sealed class StreamState
    {
        private readonly Queue<Uri> _order = new();
        public string? BroadcastId;
        public Uri? MediaPlaylistUrl;
        public DateTimeOffset ResolvedAt;
        public DateTimeOffset NextResolve;
        public readonly HashSet<Uri> Seen = [];
        public int Failures;
        public bool Stalled;
        public long SegmentsRequested;

        public void MarkSeen(Uri segment, int limit)
        {
            if (!Seen.Add(segment))
                return;
            _order.Enqueue(segment);
            while (_order.Count > limit)
                Seen.Remove(_order.Dequeue());
        }

        public void Reset()
        {
            MediaPlaylistUrl = null;
            NextResolve = DateTimeOffset.MinValue;
            Seen.Clear();
            _order.Clear();
            Failures = 0;
            Stalled = false;
        }
    }
}

public static class M3u8
{
    /// <summary>URL of the lowest-bandwidth variant of a master playlist.</summary>
    public static Uri? ParseLowestVariant(string text, Uri baseUri)
    {
        var lines = text.Split('\n', StringSplitOptions.TrimEntries);
        (long Bandwidth, Uri Uri)? best = null;
        for (var i = 0; i < lines.Length; i++)
        {
            if (!lines[i].StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
                continue;
            long bandwidth = 0;
            foreach (var attr in lines[i]["#EXT-X-STREAM-INF:".Length..].Split(','))
                if (attr.StartsWith("BANDWIDTH=", StringComparison.Ordinal))
                    long.TryParse(attr["BANDWIDTH=".Length..], out bandwidth);
            var uri = lines.Skip(i + 1).FirstOrDefault(l => l.Length > 0 && !l.StartsWith('#'));
            if (uri is not null && (best is null || bandwidth < best.Value.Bandwidth))
                best = (bandwidth, new Uri(baseUri, uri));
        }
        return best?.Uri;
    }

    /// <summary>Media segment URLs of a media playlist, oldest first.</summary>
    public static List<Uri> ParseMediaSegments(string text, Uri baseUri)
    {
        var result = new List<Uri>();
        var expectUri = false;
        foreach (var line in text.Split('\n', StringSplitOptions.TrimEntries))
        {
            if (line.Length == 0)
                continue;
            if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
                expectUri = true;
            else if (!line.StartsWith('#'))
            {
                if (expectUri)
                    result.Add(new Uri(baseUri, line));
                expectUri = false;
            }
        }
        return result;
    }
}
