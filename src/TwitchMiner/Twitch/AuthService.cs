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
    /// <summary>Client the token was issued to; a token only works with its own client id.</summary>
    public string ClientId { get; set; } = "";
    /// <summary>Kept stable across runs, like a real device.</summary>
    public string DeviceId { get; set; } = "";
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AuthState))]
internal sealed partial class AuthJsonContext : JsonSerializerContext;

/// <summary>
/// Logs in as the Twitch Android app (browser implicit-grant flow) and keeps the token in data/auth.json.
/// </summary>
public sealed class AuthService(HttpClient http, MinerPaths paths, ILogger<AuthService> logger)
{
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
            if (validated is not null && validated.Value.ClientId != TwitchConstants.ClientId)
            {
                logger.LogWarning("Saved token belongs to another Twitch client ({ClientId}), a new login is needed", validated.Value.ClientId);
                validated = null;
            }
            else if (validated is not null)
            {
                state.ClientId = validated.Value.ClientId;
                state.UserId = validated.Value.UserId;
                state.Login = validated.Value.Login;
                _state = state;
                await SaveAsync(state, ct);
                logger.LogInformation("Logged in as {Login} ({UserId})", state.Login, state.UserId);
                return state;
            }
            else
            {
                logger.LogWarning("Saved token is no longer valid, logging in again");
            }
        }

        state.AccessToken = await BrowserLoginAsync(ct);
        var info = await ValidateAsync(state.AccessToken, ct)
            ?? throw new InvalidOperationException("Twitch rejected the token right after login");
        state.UserId = info.UserId;
        state.Login = info.Login;
        state.ClientId = info.ClientId;
        _state = state;
        await SaveAsync(state, ct);
        logger.LogInformation("Logged in as {Login} ({UserId}), token saved to {Path}", state.Login, state.UserId, paths.AuthFile);
        return state;
    }

    private async Task<(string UserId, string Login, string ClientId)?> ValidateAsync(string token, CancellationToken ct)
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
        var clientId = json?["client_id"]?.GetValue<string>() ?? "";
        return userId is null || login is null ? null : (userId, login, clientId);
    }

    /// <summary>
    /// Implicit-grant login. Twitch turned off the device-code flow for the Android app client
    /// ("invalid client", 2026-10), so the user opens the authorize URL in their own browser
    /// (where they are already signed in) and pastes back the twitch.tv/#access_token=... address
    /// it lands on: into the console, or into data/login.txt when there is no console (Docker).
    /// </summary>
    private async Task<string> BrowserLoginAsync(CancellationToken ct)
    {
        var url = "https://id.twitch.tv/oauth2/authorize"
            + $"?client_id={TwitchConstants.ClientId}"
            + $"&redirect_uri={Uri.EscapeDataString(TwitchConstants.ClientUrl + "/")}"
            + "&response_type=token&scope=";
        var pasteFile = Path.Combine(paths.DataDir, "login.txt");

        logger.LogWarning("Twitch login needed. Open this link in the browser where you are signed in to Twitch:\n  {Url}\n"
            + "  When it lands on twitch.tv, copy the full address from the address bar (it contains #access_token=)\n"
            + "  and paste it here, or save it into {PasteFile}", url, pasteFile);

        // Console.ReadLine can't be cancelled; it just stays parked if the file wins.
        Task<string?>? consoleLine = Console.IsInputRedirected ? null : Task.Run(Console.ReadLine);
        while (true)
        {
            string? input = null;
            if (consoleLine is { IsCompleted: true })
            {
                input = consoleLine.Result;
                consoleLine = input is null ? null : Task.Run(Console.ReadLine);
            }
            if (string.IsNullOrWhiteSpace(input) && File.Exists(pasteFile))
            {
                input = await File.ReadAllTextAsync(pasteFile, ct);
                File.Delete(pasteFile);
            }
            if (!string.IsNullOrWhiteSpace(input))
            {
                if (ExtractToken(input) is { } token)
                    return token;
                logger.LogWarning("No access_token found in what was pasted, try again");
            }
            var delay = Task.Delay(TimeSpan.FromSeconds(2), ct);
            await (consoleLine is null ? delay : Task.WhenAny(consoleLine, delay));
            ct.ThrowIfCancellationRequested();
        }
    }

    private static string? ExtractToken(string input)
    {
        input = input.Trim();
        var i = input.IndexOf("access_token=", StringComparison.Ordinal);
        if (i >= 0)
        {
            var rest = input[(i + "access_token=".Length)..];
            var end = rest.IndexOfAny(['&', '#', ' ']);
            input = end >= 0 ? rest[..end] : rest;
        }
        return input.Length >= 20 && input.All(char.IsAsciiLetterOrDigit) ? input : null;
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
