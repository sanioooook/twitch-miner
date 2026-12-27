using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TwitchMiner.Config;
using TwitchMiner.Twitch;

namespace TwitchMiner.Notifications;

public enum NotificationTarget { Telegram, Discord, Webhook }

/// <param name="Error">Null when sent. Never contains the token or the URL.</param>
/// <param name="Wait">How long the service asked to wait.</param>
public sealed record SendResult(string? Error, bool Retry = false, TimeSpan? Wait = null);

/// <summary>Builds and sends the HTTP requests. Nothing here may put the bot token or a webhook URL into an error text.</summary>
public sealed partial class NotificationSender(HttpClient http)
{
    private const int TelegramLimit = 4096;
    private const int DiscordLimit = 2000;

    [GeneratedRegex(@"^\d+:[A-Za-z0-9_-]+$")]
    private static partial Regex TelegramToken();

    [GeneratedRegex(@"([\\*_~`|>#\[\]])")]
    private static partial Regex DiscordMarkup();

    public static bool IsConfigured(NotificationOptions options, NotificationTarget target) => target switch
    {
        NotificationTarget.Telegram => !string.IsNullOrWhiteSpace(options.Telegram.Token) && !string.IsNullOrWhiteSpace(options.Telegram.ChatId),
        NotificationTarget.Discord => !string.IsNullOrWhiteSpace(options.Discord.WebhookUrl),
        _ => !string.IsNullOrWhiteSpace(options.Webhook.Url),
    };

    public async Task<SendResult> SendAsync(NotificationOptions options, NotificationTarget target, Notification notification, CancellationToken ct)
    {
        if (Problem(options, target) is { } problem)
            return new SendResult(problem);
        var (url, body) = Request(options, target, notification);
        try
        {
            using var response = await http.PostAsync(url, Json(body), ct);
            if (response.IsSuccessStatusCode)
                return new SendResult(null);
            var status = (int)response.StatusCode;
            var answer = Parse(await response.Content.ReadAsStringAsync(ct));
            return new SendResult(Explain(status, answer),
                Retry: status >= 500 || response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout,
                Wait: RetryAfter(answer) ?? response.Headers.RetryAfter?.Delta);
        }
        catch (Exception ex) when (GqlClient.IsTransient(ex, ct))
        {
            return new SendResult(GqlClient.Describe(ex), Retry: true);
        }
    }

    /// <summary>What is wrong with a target's settings, or null.</summary>
    internal static string? Problem(NotificationOptions options, NotificationTarget target) => target switch
    {
        NotificationTarget.Telegram => TelegramToken().IsMatch(options.Telegram.Token.Trim()) ? null : "this is not a bot token (123456:ABC...)",
        NotificationTarget.Discord => Uri.TryCreate(options.Discord.WebhookUrl.Trim(), UriKind.Absolute, out var discord)
                                      && discord.Scheme == Uri.UriSchemeHttps
                                      && (IsHost(discord, "discord.com") || IsHost(discord, "discordapp.com"))
                                      && discord.AbsolutePath.StartsWith("/api/", StringComparison.Ordinal)
            ? null : "this is not a Discord webhook URL (https://discord.com/api/webhooks/...)",
        _ => Uri.TryCreate(options.Webhook.Url.Trim(), UriKind.Absolute, out var url) && url.Scheme is "http" or "https"
            ? null : "this is not an http(s) URL",
    };

    private static bool IsHost(Uri url, string host) =>
        url.Host.Equals(host, StringComparison.OrdinalIgnoreCase) || url.Host.EndsWith("." + host, StringComparison.OrdinalIgnoreCase);

    internal static (string Url, JsonObject Body) Request(NotificationOptions options, NotificationTarget target, Notification n) => target switch
    {
        NotificationTarget.Telegram => (TelegramUrl(options, "sendMessage"), new JsonObject
        {
            ["chat_id"] = options.Telegram.ChatId.Trim(),
            ["text"] = Cut(Message(n, t => t), TelegramLimit),
            ["link_preview_options"] = new JsonObject { ["is_disabled"] = true },
        }),
        NotificationTarget.Discord => (options.Discord.WebhookUrl.Trim(), new JsonObject
        {
            ["content"] = Cut(Message(n, EscapeDiscord), DiscordLimit),
            // Stream titles and chat messages are other people's text: "@everyone" in them must not ping anyone
            ["allowed_mentions"] = new JsonObject { ["parse"] = new JsonArray() },
        }),
        _ => (options.Webhook.Url.Trim(), WebhookBody(n)),
    };

    private static string TelegramUrl(NotificationOptions options, string method) =>
        $"https://api.telegram.org/bot{options.Telegram.Token.Trim()}/{method}";

    private static JsonObject WebhookBody(Notification n)
    {
        var data = new JsonObject();
        foreach (var (name, value) in n.Data)
            data[name] = value;
        return new JsonObject
        {
            ["event"] = n.Type == "test" ? "test" : JsonNamingPolicy.CamelCase.ConvertName(n.Event.ToString()),
            ["type"] = n.Type,
            ["account"] = n.Account,
            ["channel"] = n.Channel,
            ["title"] = n.Title,
            ["text"] = n.Text,
            ["data"] = data,
            ["time"] = n.Time.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        };
    }

    /// <summary>"📦 [account] Title", then the text on its own line.</summary>
    internal static string Message(Notification n, Func<string, string> escape)
    {
        var icon = (n.Event, n.Type) switch
        {
            (_, "test") => "✅",
            (NotificationEvent.DropClaimed, _) => "📦",
            (_, "betWon") => "🏆",
            (_, "betLost") => "💸",
            (_, "betRefunded") => "↩️",
            (NotificationEvent.BetPlaced, _) => "🍀",
            (NotificationEvent.BetLimit, _) => "⏸️",
            (NotificationEvent.StreamOnline, _) => "🥳",
            (NotificationEvent.ChatMention, _) => "💬",
            (NotificationEvent.LoginNeeded, _) => "🔑",
            _ => "⬆️",
        };
        var account = n.Account is null ? "" : escape($"[{n.Account}] ");
        return $"{icon} {account}{escape(n.Title)}" + (n.Text.Length == 0 ? "" : "\n" + escape(n.Text));
    }

    /// <summary>Names like some_streamer_ must not turn into italics. Links stay as they are.</summary>
    internal static string EscapeDiscord(string text) => string.Join(' ', text.Split(' ').Select(word =>
        word.StartsWith("https://", StringComparison.Ordinal) ? word : DiscordMarkup().Replace(word, @"\$1")));

    internal static string Cut(string text, int max)
    {
        if (text.Length <= max)
            return text;
        var end = max - 1;
        if (char.IsHighSurrogate(text[end - 1]))
            end--; // half an emoji is invalid text
        return text[..end] + "…";
    }

    // === Telegram chat lookup ===

    /// <summary>The chat that last wrote to the bot, so nobody has to look for a chat id. Null chat with a null error:
    /// nobody has written yet.</summary>
    public async Task<(string? Id, string? Name, string? Error)> FindTelegramChatAsync(NotificationOptions options, CancellationToken ct)
    {
        if (Problem(options, NotificationTarget.Telegram) is { } problem)
            return (null, null, problem);
        try
        {
            using var response = await http.GetAsync(TelegramUrl(options, "getUpdates"), ct);
            var answer = Parse(await response.Content.ReadAsStringAsync(ct));
            if (!response.IsSuccessStatusCode)
                return (null, null, Explain((int)response.StatusCode, answer));
            var chat = LastChat(answer);
            return (chat?.Id, chat?.Name, null);
        }
        catch (Exception ex) when (GqlClient.IsTransient(ex, ct))
        {
            return (null, null, GqlClient.Describe(ex));
        }
    }

    internal static (string Id, string Name)? LastChat(JsonNode? updates)
    {
        if (updates?["result"] is not JsonArray items)
            return null;
        foreach (var item in items.Reverse())
        {
            var chat = item?["message"]?["chat"] ?? item?["my_chat_member"]?["chat"] ?? item?["channel_post"]?["chat"];
            if (chat?["id"]?.GetValue<long>() is not { } id)
                continue;
            var name = chat["title"]?.GetValue<string>() ?? chat["username"]?.GetValue<string>() ?? chat["first_name"]?.GetValue<string>() ?? "";
            return (id.ToString(CultureInfo.InvariantCulture), name);
        }
        return null;
    }

    // === Answers ===

    private static StringContent Json(JsonObject body) => new(body.ToJsonString(), Encoding.UTF8, "application/json");

    private static JsonNode? Parse(string text)
    {
        try { return JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { return null; }
    }

    /// <summary>Telegram says why in "description", Discord in "message".</summary>
    private static string Explain(int status, JsonNode? answer)
    {
        var why = (answer?["description"] ?? answer?["message"]) is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        return why is null ? $"HTTP {status}" : $"HTTP {status}: {Cut(why, 200)}";
    }

    /// <summary>Telegram: parameters.retry_after, Discord: retry_after (seconds, may be a fraction).</summary>
    private static TimeSpan? RetryAfter(JsonNode? answer) =>
        (answer?["parameters"]?["retry_after"] ?? answer?["retry_after"]) is JsonValue value && value.TryGetValue<double>(out var seconds)
            ? TimeSpan.FromSeconds(Math.Clamp(seconds, 0, 3600)) : null;
}
