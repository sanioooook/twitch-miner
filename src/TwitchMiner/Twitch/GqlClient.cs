using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace TwitchMiner.Twitch;

/// <summary>Twitch's private GraphQL API (the one the website uses), via persisted queries.</summary>
public sealed partial class GqlClient(HttpClient http, AuthService auth, ILogger<GqlClient> logger)
{
    private readonly string _clientSessionId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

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

        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, TwitchConstants.GqlUrl)
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            request.Headers.TryAddWithoutValidation("Authorization", $"OAuth {state.AccessToken}");
            request.Headers.TryAddWithoutValidation("Client-Id", TwitchConstants.ClientId);
            request.Headers.TryAddWithoutValidation("Client-Session-Id", _clientSessionId);
            // Same header set as the Android app client in DevilXD's miner (no Client-Version there).
            request.Headers.TryAddWithoutValidation("X-Device-Id", state.DeviceId);
            request.Headers.TryAddWithoutValidation("User-Agent", TwitchConstants.AppUserAgent);
            request.Headers.TryAddWithoutValidation("Origin", TwitchConstants.ClientUrl);
            request.Headers.TryAddWithoutValidation("Referer", TwitchConstants.ClientUrl);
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
                    if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                        await auth.OnUnauthorizedAsync(ct);
                    return null;
                }
                return JsonNode.Parse(text);
            }
            catch (Exception ex) when (IsTransient(ex, ct) && attempt < 3)
            {
                logger.LogWarning("GQL request failed ({Message}), retrying", Describe(ex));
                await Task.Delay(TimeSpan.FromSeconds(3 * attempt), ct);
            }
            catch (Exception ex) when (IsTransient(ex, ct))
            {
                logger.LogError("GQL request failed: {Message}", Describe(ex));
                return null;
            }
        }
    }

    /// <summary>A network error or HttpClient's timeout. The timeout is a TaskCanceledException too, but our token
    /// isn't cancelled then: treating it as a shutdown once stopped the whole miner silently.</summary>
    internal static bool IsTransient(Exception ex, CancellationToken ct) =>
        ex is HttpRequestException || ex is TaskCanceledException && !ct.IsCancellationRequested;

    /// <summary>"The operation was canceled" says nothing: name the timeout.</summary>
    internal static string Describe(Exception ex) => ex is TaskCanceledException ? "no answer in time" : ex.Message;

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
