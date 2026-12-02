using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace TwitchMiner.Twitch;

public sealed class AuthState
{
    public string AccessToken { get; set; } = "";
    public string UserId { get; set; } = "";
    public string Login { get; set; } = "";
    /// <summary>Kept stable across runs, like a real device.</summary>
    public string DeviceId { get; set; } = "";
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AuthState))]
internal sealed partial class AuthJsonContext : JsonSerializerContext;

/// <summary>
/// Logs in with the Android TV device-code flow (open twitch.tv/activate, type the code)
/// and keeps the token in data/auth.json.
/// </summary>
public sealed class AuthService(HttpClient http, MinerPaths paths, ILogger<AuthService> logger)
{
    private const string Scopes = "channel_read chat:read user_blocks_edit user_blocks_read user_follows_edit user_read";

    private AuthState? _state;

    public AuthState State => _state ?? throw new InvalidOperationException("Not logged in yet");

    public async Task<AuthState> EnsureLoggedInAsync(CancellationToken ct)
    {
        var state = await LoadAsync(ct) ?? new AuthState();
        if (string.IsNullOrEmpty(state.DeviceId))
            state.DeviceId = RandomAlphaNumeric(32);

        if (!string.IsNullOrEmpty(state.AccessToken))
        {
            var validated = await ValidateAsync(state.AccessToken, ct);
            if (validated is not null)
            {
                state.UserId = validated.Value.UserId;
                state.Login = validated.Value.Login;
                _state = state;
                await SaveAsync(state, ct);
                logger.LogInformation("Logged in as {Login} ({UserId})", state.Login, state.UserId);
                return state;
            }
            logger.LogWarning("Saved token is no longer valid, logging in again");
        }

        state.AccessToken = await DeviceLoginAsync(state.DeviceId, ct);
        var info = await ValidateAsync(state.AccessToken, ct)
            ?? throw new InvalidOperationException("Twitch rejected the token right after login");
        state.UserId = info.UserId;
        state.Login = info.Login;
        _state = state;
        await SaveAsync(state, ct);
        logger.LogInformation("Logged in as {Login} ({UserId}), token saved to {Path}", state.Login, state.UserId, paths.AuthFile);
        return state;
    }

    private async Task<(string UserId, string Login)?> ValidateAsync(string token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://id.twitch.tv/oauth2/validate");
        request.Headers.TryAddWithoutValidation("Authorization", $"OAuth {token}");
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            return null;
        response.EnsureSuccessStatusCode();
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
        var userId = json?["user_id"]?.GetValue<string>();
        var login = json?["login"]?.GetValue<string>();
        return userId is null || login is null ? null : (userId, login);
    }

    private async Task<string> DeviceLoginAsync(string deviceId, CancellationToken ct)
    {
        while (true)
        {
            var start = await PostFormAsync("https://id.twitch.tv/oauth2/device", deviceId, new()
            {
                ["client_id"] = TwitchConstants.ClientId,
                ["scopes"] = Scopes,
            }, ct);
            if (start.Status != HttpStatusCode.OK || start.Json is null)
                throw new InvalidOperationException($"Device login start failed: {start.Status} {start.Json}");

            var deviceCode = start.Json["device_code"]!.GetValue<string>();
            var userCode = start.Json["user_code"]!.GetValue<string>();
            var interval = start.Json["interval"]?.GetValue<int>() ?? 5;
            var expiresAt = DateTimeOffset.UtcNow.AddSeconds(start.Json["expires_in"]?.GetValue<int>() ?? 1800);

            logger.LogWarning("Open https://www.twitch.tv/activate and enter the code {UserCode} (valid {Minutes} min)",
                userCode, (int)(expiresAt - DateTimeOffset.UtcNow).TotalMinutes);

            while (DateTimeOffset.UtcNow < expiresAt)
            {
                await Task.Delay(TimeSpan.FromSeconds(interval), ct);
                var poll = await PostFormAsync("https://id.twitch.tv/oauth2/token", deviceId, new()
                {
                    ["client_id"] = TwitchConstants.ClientId,
                    ["device_code"] = deviceCode,
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                }, ct);

                if (poll.Status == HttpStatusCode.OK && poll.Json?["access_token"] is { } token)
                    return token.GetValue<string>();

                var message = poll.Json?["message"]?.GetValue<string>() ?? "";
                if (message == "authorization_pending")
                    continue;
                if (message == "slow_down")
                {
                    interval += 5;
                    continue;
                }
                logger.LogWarning("Device login: {Message}, requesting a new code", message);
                break;
            }
        }
    }

    private async Task<(HttpStatusCode Status, JsonNode? Json)> PostFormAsync(
        string url, string deviceId, Dictionary<string, string> form, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(form) };
        request.Headers.TryAddWithoutValidation("Client-Id", TwitchConstants.ClientId);
        request.Headers.TryAddWithoutValidation("X-Device-Id", deviceId);
        request.Headers.TryAddWithoutValidation("User-Agent", TwitchConstants.TvUserAgent);
        request.Headers.TryAddWithoutValidation("Origin", "https://android.tv.twitch.tv");
        request.Headers.TryAddWithoutValidation("Referer", "https://android.tv.twitch.tv/");
        using var response = await http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        JsonNode? json = null;
        try { json = JsonNode.Parse(body); } catch (JsonException) { }
        return (response.StatusCode, json);
    }

    private async Task<AuthState?> LoadAsync(CancellationToken ct)
    {
        if (!File.Exists(paths.AuthFile))
            return null;
        await using var stream = File.OpenRead(paths.AuthFile);
        return await JsonSerializer.DeserializeAsync(stream, AuthJsonContext.Default.AuthState, ct);
    }

    private async Task SaveAsync(AuthState state, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(paths.AuthFile)!);
        var tmp = paths.AuthFile + ".tmp";
        await using (var stream = File.Create(tmp))
            await JsonSerializer.SerializeAsync(stream, state, AuthJsonContext.Default.AuthState, ct);
        File.Move(tmp, paths.AuthFile, overwrite: true);
    }

    private static string RandomAlphaNumeric(int length)
    {
        const string chars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
        return RandomNumberGenerator.GetString(chars, length);
    }
}

public sealed class MinerPaths(string dataDir)
{
    public string DataDir { get; } = Path.GetFullPath(dataDir);
    public string AuthFile => Path.Combine(DataDir, "auth.json");
}
