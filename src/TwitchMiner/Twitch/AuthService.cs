using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using TwitchMiner.Notifications;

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
public sealed class AuthService(HttpClient http, MinerPaths paths, AccountNotifier notifier, ILogger<AuthService> logger)
{
    private AuthState? _state;
    private string? _submitted;
    private DateTimeOffset _rejectedCheckAt;
    private bool _tokenLost;

    public AuthState State => _state ?? throw new InvalidOperationException("Not logged in yet");

    public bool IsLoggedIn => _state is not null;

    /// <summary>Set while waiting for the user to log in (the dashboard shows it).</summary>
    public string? PendingLoginUrl { get; private set; }

    /// <summary>The twitch.tv/#access_token=... address pasted on the dashboard.</summary>
    public void SubmitLogin(string pasted) => Volatile.Write(ref _submitted, pasted);

    public async Task<AuthState> EnsureLoggedInAsync(CancellationToken ct)
    {
        if (_state is not null)
            return _state;
        var state = await LoadAsync(ct) ?? new AuthState();
        if (string.IsNullOrEmpty(state.DeviceId))
            state.DeviceId = RandomAlphaNumeric(32);

        if (!string.IsNullOrEmpty(state.AccessToken))
        {
            var validated = await ValidateWhenOnlineAsync(state.AccessToken, ct);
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

    /// <summary>
    /// Twitch answered 401 while mining: check whether the token itself is dead (password changed, sessions signed
    /// out) and say so once. The new login happens on the next start.
    /// </summary>
    public async Task OnUnauthorizedAsync(CancellationToken ct)
    {
        if (_state is not { } state || _tokenLost || DateTimeOffset.UtcNow - _rejectedCheckAt < TimeSpan.FromMinutes(5))
            return;
        _rejectedCheckAt = DateTimeOffset.UtcNow;
        try
        {
            if (await ValidateAsync(state.AccessToken, ct) is not null)
                return;
        }
        catch (Exception ex) when (GqlClient.IsTransient(ex, ct))
        {
            return;
        }
        _tokenLost = true;
        logger.LogError("Twitch no longer accepts the saved login of {Login}: restart the miner and log in again", state.Login);
        notifier.Send(NotificationEvent.LoginNeeded, null, "n.loginLost", [], textKey: "n.loginLost.text");
    }

    /// <summary>Right after the PC starts the network may not be up yet: wait for it instead of giving up.</summary>
    private async Task<(string UserId, string Login, string ClientId)?> ValidateWhenOnlineAsync(string token, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await ValidateAsync(token, ct);
            }
            catch (Exception ex) when (GqlClient.IsTransient(ex, ct))
            {
                var wait = TimeSpan.FromSeconds(Math.Min(10 * attempt, 60));
                if (attempt == 1)
                    logger.LogWarning("Can't reach Twitch ({Message}), waiting for the network", GqlClient.Describe(ex));
                else
                    logger.LogDebug("Twitch still unreachable ({Message}), next try in {Wait}", GqlClient.Describe(ex), wait);
                await Task.Delay(wait, ct);
            }
        }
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
            + "  and paste it here, on the dashboard, or save it into {PasteFile}.\n"
            + "  Several accounts: sign in to Twitch with the right one first (or use a private window)", url, pasteFile);

        PendingLoginUrl = url;
        notifier.Send(NotificationEvent.LoginNeeded, null, "n.loginNeeded", [], textKey: "n.loginNeeded.text");
        try
        {
            while (true)
            {
                var input = Interlocked.Exchange(ref _submitted, null);
                if (string.IsNullOrWhiteSpace(input) && ConsoleInput.TryRead(out var line))
                    input = line;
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
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }
        finally
        {
            PendingLoginUrl = null;
        }
    }

    /// <summary>The token from a pasted address with "#access_token=...", or a bare token; null if neither.</summary>
    internal static string? ExtractToken(string input)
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

public sealed class MinerPaths(string dataDir, string configFile = "config.json")
{
    public string DataDir { get; } = Path.GetFullPath(dataDir);
    /// <summary>The config.json in use; the dashboard edits it.</summary>
    public string ConfigFile { get; } = Path.GetFullPath(configFile);
    public string AuthFile => Path.Combine(DataDir, "auth.json");
}
