using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using TwitchMiner.Mining;
using TwitchMiner.Twitch;

namespace TwitchMiner.Watching;

/// <summary>
/// Sends the "minute-watched" analytics event the web player sends once a minute.
/// Twitch uses it for watch-time channel points and the watch streak.
/// </summary>
public sealed partial class SpadeReporter(HttpClient http, AuthService auth, ILogger<SpadeReporter> logger)
{
    private static readonly TimeSpan SpadeUrlMaxAge = TimeSpan.FromHours(6);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private string? _spadeUrl;
    private DateTimeOffset _spadeUrlAt;

    [GeneratedRegex(@"(https://static\.twitchcdn\.net/config/settings\.[^""]*?\.js|https://assets\.twitch\.tv/config/settings\.[^""]*?\.js)")]
    private static partial Regex SettingsJsRegex();

    [GeneratedRegex(@"""spade_url"":""(.*?)""")]
    private static partial Regex SpadeUrlRegex();

    public async Task<bool> SendMinuteWatchedAsync(Channel channel, CancellationToken ct)
    {
        var spade = await GetSpadeUrlAsync(channel.Login, ct);
        if (spade is null || channel.BroadcastId is null)
            return false;

        var properties = new JsonObject
        {
            ["channel_id"] = channel.Id,
            ["broadcast_id"] = channel.BroadcastId,
            ["player"] = "site",
            ["user_id"] = auth.State.UserId,
            ["live"] = true,
            ["channel"] = channel.Login,
        };
        if (channel.Game is not null && channel.Settings.ClaimDrops == true)
        {
            properties["game"] = channel.Game.Name;
            properties["game_id"] = channel.Game.Id;
        }
        var payload = new JsonArray(new JsonObject { ["event"] = "minute-watched", ["properties"] = properties });
        var data = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload.ToJsonString()));

        using var request = new HttpRequestMessage(HttpMethod.Post, spade)
        {
            Content = new FormUrlEncodedContent([new("data", data)]),
        };
        request.Headers.UserAgent.ParseAdd(TwitchConstants.BrowserUserAgent);
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException && !ct.IsCancellationRequested)
        {
            // A dropped connection or a timeout: the next minute's event simply goes out as usual
            logger.LogWarning("minute-watched for {Login} not sent ({Message}), next try in a minute", channel.Login, ex.Message);
            return false;
        }
        using var _ = response;
        if ((int)response.StatusCode == 204)
            return true;
        logger.LogDebug("minute-watched for {Login}: HTTP {Status}", channel.Login, (int)response.StatusCode);
        if ((int)response.StatusCode >= 400)
            _spadeUrl = null; // fetch it again next time
        return false;
    }

    private async Task<string?> GetSpadeUrlAsync(string login, CancellationToken ct)
    {
        if (_spadeUrl is not null && DateTimeOffset.UtcNow - _spadeUrlAt < SpadeUrlMaxAge)
            return _spadeUrl;
        await _lock.WaitAsync(ct);
        try
        {
            if (_spadeUrl is not null && DateTimeOffset.UtcNow - _spadeUrlAt < SpadeUrlMaxAge)
                return _spadeUrl;

            var page = await GetTextAsync($"{TwitchConstants.WebUrl}/{login}", ct);
            var settingsUrl = page is null ? null : SettingsJsRegex().Match(page) is { Success: true } m ? m.Groups[1].Value : null;
            if (settingsUrl is null)
            {
                logger.LogWarning("Can't find the settings script on the channel page, minute-watched events are off for now");
                return null;
            }
            var settings = await GetTextAsync(settingsUrl, ct);
            var spade = settings is null ? null : SpadeUrlRegex().Match(settings) is { Success: true } s ? s.Groups[1].Value : null;
            if (spade is null)
            {
                logger.LogWarning("Can't find spade_url in {Url}", settingsUrl);
                return null;
            }
            _spadeUrl = spade;
            _spadeUrlAt = DateTimeOffset.UtcNow;
            logger.LogDebug("Spade URL {Url}", spade);
            return spade;
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning("Spade URL lookup failed: {Message}", ex.Message);
            return null;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<string?> GetTextAsync(string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(TwitchConstants.BrowserUserAgent);
        using var response = await http.SendAsync(request, ct);
        return response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(ct) : null;
    }
}
