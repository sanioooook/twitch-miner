using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace TwitchMiner.Twitch;

/// <summary>Twitch's private GraphQL API (the one the website uses), via persisted queries.</summary>
public sealed partial class GqlClient(HttpClient http, AuthService auth, ILogger<GqlClient> logger)
{
    private static readonly TimeSpan ClientVersionMaxAge = TimeSpan.FromHours(1);

    private readonly string _clientSessionId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    private readonly SemaphoreSlim _versionLock = new(1, 1);
    private string _clientVersion = TwitchConstants.DefaultClientVersion;
    private DateTimeOffset _clientVersionAt = DateTimeOffset.MinValue;

    [GeneratedRegex(@"window\.__twilightBuildID\s*=\s*""([0-9a-fA-F-]{36})""")]
    private static partial Regex TwilightBuildIdRegex();

    /// <summary>Runs one operation. Returns the "data" node, or null when Twitch returned errors or nothing.</summary>
    public async Task<JsonNode?> QueryAsync(GqlOperation op, JsonObject? variables, CancellationToken ct)
    {
        var response = await SendAsync(BuildBody(op, variables), ct);
        return ExtractData(op, response);
    }

    /// <summary>Runs several operations in one request (Twitch allows batches of up to ~35).</summary>
    public async Task<List<JsonNode?>> QueryBatchAsync(IReadOnlyList<(GqlOperation Op, JsonObject? Variables)> items, CancellationToken ct)
    {
        var body = new JsonArray();
        foreach (var (op, variables) in items)
            body.Add((JsonNode)BuildBody(op, variables));
        var response = await SendAsync(body, ct);
        var result = new List<JsonNode?>(items.Count);
        if (response is JsonArray array)
        {
            for (var i = 0; i < items.Count; i++)
                result.Add(i < array.Count ? ExtractData(items[i].Op, array[i]) : null);
        }
        else
        {
            logger.LogWarning("Batch GQL request returned a non-array response: {Response}", Truncate(response));
            result.AddRange(Enumerable.Repeat<JsonNode?>(null, items.Count));
        }
        return result;
    }

    private static JsonObject BuildBody(GqlOperation op, JsonObject? variables) => new()
    {
        ["operationName"] = op.Name,
        ["variables"] = variables ?? new JsonObject(),
        ["extensions"] = new JsonObject
        {
            ["persistedQuery"] = new JsonObject { ["version"] = 1, ["sha256Hash"] = op.Hash },
        },
    };

    private JsonNode? ExtractData(GqlOperation op, JsonNode? response)
    {
        if (response is null)
            return null;
        if (response["errors"] is JsonArray { Count: > 0 } errors)
        {
            var message = errors[0]?["message"]?.GetValue<string>() ?? errors.ToJsonString();
            if (message.Contains("PersistedQueryNotFound", StringComparison.OrdinalIgnoreCase))
                logger.LogError("GQL {Operation}: hash is outdated (PersistedQueryNotFound), update it in TwitchConstants.cs", op.Name);
            else
                logger.LogWarning("GQL {Operation} error: {Message}", op.Name, message);
            return response["data"] is JsonObject partial && partial.Count > 0 ? partial : null;
        }
        return response["data"];
    }

    private async Task<JsonNode?> SendAsync(JsonNode body, CancellationToken ct)
    {
        var state = auth.State;
        var clientVersion = await GetClientVersionAsync(ct);

        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, TwitchConstants.GqlUrl)
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            request.Headers.TryAddWithoutValidation("Authorization", $"OAuth {state.AccessToken}");
            request.Headers.TryAddWithoutValidation("Client-Id", TwitchConstants.ClientId);
            request.Headers.TryAddWithoutValidation("Client-Session-Id", _clientSessionId);
            request.Headers.TryAddWithoutValidation("Client-Version", clientVersion);
            request.Headers.TryAddWithoutValidation("X-Device-Id", state.DeviceId);
            request.Headers.UserAgent.ParseAdd(TwitchConstants.BrowserUserAgent);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            try
            {
                using var response = await http.SendAsync(request, ct);
                var text = await response.Content.ReadAsStringAsync(ct);
                if (!response.IsSuccessStatusCode)
                {
                    logger.LogWarning("GQL HTTP {Status}: {Body}", (int)response.StatusCode, Truncate(text));
                    if ((int)response.StatusCode >= 500 && attempt < 3)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(2 * attempt), ct);
                        continue;
                    }
                    return null;
                }
                return JsonNode.Parse(text);
            }
            catch (HttpRequestException ex) when (attempt < 3)
            {
                logger.LogWarning("GQL request failed ({Message}), retrying", ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(3 * attempt), ct);
            }
            catch (HttpRequestException ex)
            {
                logger.LogError("GQL request failed: {Message}", ex.Message);
                return null;
            }
        }
    }

    /// <summary>The web client's build id; Twitch is more suspicious of requests with a stale one.</summary>
    private async Task<string> GetClientVersionAsync(CancellationToken ct)
    {
        if (DateTimeOffset.UtcNow - _clientVersionAt < ClientVersionMaxAge)
            return _clientVersion;

        await _versionLock.WaitAsync(ct);
        try
        {
            if (DateTimeOffset.UtcNow - _clientVersionAt < ClientVersionMaxAge)
                return _clientVersion;
            _clientVersionAt = DateTimeOffset.UtcNow;
            using var request = new HttpRequestMessage(HttpMethod.Get, TwitchConstants.WebUrl);
            request.Headers.UserAgent.ParseAdd(TwitchConstants.BrowserUserAgent);
            using var response = await http.SendAsync(request, ct);
            var html = await response.Content.ReadAsStringAsync(ct);
            var match = TwilightBuildIdRegex().Match(html);
            if (match.Success)
            {
                _clientVersion = match.Groups[1].Value;
                logger.LogDebug("Client version {Version}", _clientVersion);
            }
            else
            {
                logger.LogDebug("Client version not found on twitch.tv, keeping {Version}", _clientVersion);
            }
        }
        catch (HttpRequestException ex)
        {
            logger.LogDebug("Client version refresh failed: {Message}", ex.Message);
        }
        finally
        {
            _versionLock.Release();
        }
        return _clientVersion;
    }

    internal static string Truncate(object? value, int max = 500)
    {
        var s = value switch
        {
            null => "null",
            JsonNode node => node.ToJsonString(),
            _ => value.ToString() ?? "",
        };
        return s.Length <= max ? s : s[..max] + "…";
    }
}
