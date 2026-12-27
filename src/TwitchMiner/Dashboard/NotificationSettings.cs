using System.Text.Json.Nodes;
using TwitchMiner.Config;

namespace TwitchMiner.Dashboard;

/// <summary>
/// The "notifications" section as the page sees it. The bot token and webhook URLs are secrets (whoever has them can
/// write as you), so the page only gets a mask; a mask that comes back means "keep the saved value".
/// </summary>
internal static class NotificationSettings
{
    private const string Dots = "••••••••";
    private static readonly (string Section, string Key)[] Secrets = [("telegram", "token"), ("discord", "webhookUrl"), ("webhook", "url")];

    /// <summary>The dots and the last 4 characters, enough to recognize a value.</summary>
    internal static string Mask(string secret) =>
        secret.Length == 0 ? "" : Dots + (secret.Length >= 16 ? secret[^4..] : "");

    public static JsonObject ForPage(NotificationOptions options)
    {
        var e = options.Events;
        return new JsonObject
        {
            ["language"] = options.Language,
            ["events"] = new JsonObject
            {
                ["dropClaimed"] = e.DropClaimed,
                ["betResult"] = e.BetResult,
                ["betPlaced"] = e.BetPlaced,
                ["betLimit"] = e.BetLimit,
                ["streamOnline"] = e.StreamOnline,
                ["chatMention"] = e.ChatMention,
                ["loginNeeded"] = e.LoginNeeded,
                ["updateAvailable"] = e.UpdateAvailable,
            },
            ["telegram"] = new JsonObject { ["token"] = Mask(options.Telegram.Token.Trim()), ["chatId"] = options.Telegram.ChatId },
            ["discord"] = new JsonObject { ["webhookUrl"] = Mask(options.Discord.WebhookUrl.Trim()) },
            ["webhook"] = new JsonObject { ["url"] = Mask(options.Webhook.Url.Trim()) },
        };
    }

    /// <summary>What the page sent, with masks replaced by the saved values and anything unknown left out.</summary>
    public static NotificationOptions FromPage(JsonObject page, NotificationOptions saved)
    {
        string Value(string section, string key, string old)
        {
            var text = page[section]?[key] switch
            {
                null => old,
                JsonValue v when v.TryGetValue<string>(out var s) => s.Trim(),
                var other => throw new InvalidDataException($"{section}.{key} must be text, not {other.GetValueKind()}"),
            };
            // Any mask, not only the current one: another open page may have changed the value meanwhile
            return Secrets.Contains((section, key)) && text.StartsWith(Dots, StringComparison.Ordinal) ? old : text;
        }
        bool Event(string key, bool old) => page["events"]?[key]?.GetValue<bool>() ?? old;

        var e = saved.Events;
        return new NotificationOptions
        {
            Language = page["language"]?.GetValue<string>() ?? saved.Language,
            Events = new NotificationEvents
            {
                DropClaimed = Event("dropClaimed", e.DropClaimed),
                BetResult = Event("betResult", e.BetResult),
                BetPlaced = Event("betPlaced", e.BetPlaced),
                BetLimit = Event("betLimit", e.BetLimit),
                StreamOnline = Event("streamOnline", e.StreamOnline),
                ChatMention = Event("chatMention", e.ChatMention),
                LoginNeeded = Event("loginNeeded", e.LoginNeeded),
                UpdateAvailable = Event("updateAvailable", e.UpdateAvailable),
            },
            Telegram = new TelegramOptions
            {
                Token = Value("telegram", "token", saved.Telegram.Token),
                ChatId = Value("telegram", "chatId", saved.Telegram.ChatId),
            },
            Discord = new DiscordOptions { WebhookUrl = Value("discord", "webhookUrl", saved.Discord.WebhookUrl) },
            Webhook = new WebhookOptions { Url = Value("webhook", "url", saved.Webhook.Url) },
        };
    }

    /// <summary>The section for the config file: the page's shape with the real secrets.</summary>
    public static JsonObject ForFile(NotificationOptions options)
    {
        var json = ForPage(options);
        json["telegram"]!["token"] = options.Telegram.Token;
        json["discord"]!["webhookUrl"] = options.Discord.WebhookUrl;
        json["webhook"]!["url"] = options.Webhook.Url;
        return json;
    }
}
