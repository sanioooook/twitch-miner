using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TwitchMiner.Accounts;
using TwitchMiner.Config;
using TwitchMiner.Dashboard;
using TwitchMiner.Twitch;

namespace TwitchMiner.Notifications;

/// <summary>One name per switch in <see cref="NotificationEvents"/>.</summary>
public enum NotificationEvent { DropClaimed, BetResult, BetPlaced, BetLimit, StreamOnline, ChatMention, LoginNeeded, UpdateAvailable }

/// <param name="Type">What exactly happened: "betWon", "betLost"... (the text key without its prefix).</param>
/// <param name="Text">Second line: the prediction, the stream's title, the chat message. May be empty.</param>
/// <param name="Data">The values used in the title, for webhooks.</param>
public sealed record Notification(NotificationEvent Event, string Type, string? Account, string? Channel, string Title, string Text,
    IReadOnlyList<(string Name, string Value)> Data, DateTimeOffset Time);

/// <summary>The notifier as one account's services see it.</summary>
public sealed class AccountNotifier(Notifier notifier, string account)
{
    public void Send(NotificationEvent what, string? channel, string key, IReadOnlyList<(string Name, string Value)> vars,
        string? text = null, string? textKey = null) =>
        notifier.Send(what, account, channel, key, vars, text, textKey);
}

/// <summary>
/// Sends messages about what the miner does to Telegram, Discord and a webhook, whichever are filled in.
/// <see cref="Send"/> only queues: mining never waits for a messenger. Each service has its own queue, so one that
/// is down doesn't hold up the others. Texts come from the dashboard dictionaries (keys "n.*").
/// </summary>
public sealed partial class Notifier : BackgroundService
{
    private static readonly TimeSpan[] RetryAfter = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10)];

    private readonly IOptionsMonitor<MinerOptions> _options;
    private readonly ILogger<Notifier> _logger;
    private readonly NotificationSender _sender;
    private readonly Dictionary<NotificationTarget, Channel<Notification>> _queues =
        Enum.GetValues<NotificationTarget>().ToDictionary(t => t, _ => System.Threading.Channels.Channel.CreateBounded<Notification>(
            new BoundedChannelOptions(200) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true }));

    public Notifier(IOptionsMonitor<MinerOptions> options, ILogger<Notifier> logger)
        : this(options, logger, new NotificationSender(new HttpClient { Timeout = TimeSpan.FromSeconds(20) })) { }

    internal Notifier(IOptionsMonitor<MinerOptions> options, ILogger<Notifier> logger, NotificationSender sender)
    {
        _options = options;
        _logger = logger;
        _sender = sender;
    }

    public NotificationSender Sender => _sender;

    public void Send(NotificationEvent what, string? account, string? channel, string key, IReadOnlyList<(string Name, string Value)> vars,
        string? text = null, string? textKey = null)
    {
        var options = _options.CurrentValue.Notifications;
        if (!IsOn(options.Events, what))
            return;
        var targets = _queues.Keys.Where(t => NotificationSender.IsConfigured(options, t)).ToList();
        if (targets.Count == 0)
            return;

        // With one account its name is noise
        var label = AccountTags.Multiple ? AccountTags.Get(account)?.Label : null;
        var notification = new Notification(what, key[(key.IndexOf('.') + 1)..], label, channel,
            Text(options.Language, key, vars), textKey is null ? text ?? "" : Text(options.Language, textKey, vars), vars, DateTimeOffset.UtcNow);
        foreach (var target in targets)
            _queues[target].Writer.TryWrite(notification);
    }

    protected override Task ExecuteAsync(CancellationToken ct) =>
        Task.WhenAll(_queues.Select(q => RunAsync(q.Key, q.Value.Reader, ct)));

    private async Task RunAsync(NotificationTarget target, ChannelReader<Notification> queue, CancellationToken ct)
    {
        try
        {
            await foreach (var notification in queue.ReadAllAsync(ct))
                await DeliverAsync(target, notification, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task DeliverAsync(NotificationTarget target, Notification notification, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var options = _options.CurrentValue.Notifications; // fixed settings apply to messages already waiting
            if (!NotificationSender.IsConfigured(options, target))
                return;
            SendResult result;
            try
            {
                result = await _sender.SendAsync(options, target, notification, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                result = new SendResult("unexpected " + ex.GetType().Name, Retry: false);
            }
            if (result.Error is null)
            {
                _logger.LogDebug("Notification sent to {Target}: {Title}", target, notification.Title);
                return;
            }
            if (!result.Retry || attempt >= RetryAfter.Length)
            {
                _logger.LogWarning("Notification to {Target} failed: {Error}", target, result.Error);
                return;
            }
            var wait = result.Wait is { } asked && asked > RetryAfter[attempt] ? asked : RetryAfter[attempt];
            _logger.LogDebug("Notification to {Target} failed ({Error}), next try in {Wait}", target, result.Error, wait);
            await Task.Delay(wait, ct);
        }
    }

    internal static bool IsOn(NotificationEvents events, NotificationEvent what) => what switch
    {
        NotificationEvent.DropClaimed => events.DropClaimed,
        NotificationEvent.BetResult => events.BetResult,
        NotificationEvent.BetPlaced => events.BetPlaced,
        NotificationEvent.BetLimit => events.BetLimit,
        NotificationEvent.StreamOnline => events.StreamOnline,
        NotificationEvent.ChatMention => events.ChatMention,
        NotificationEvent.LoginNeeded => events.LoginNeeded,
        NotificationEvent.UpdateAvailable => events.UpdateAvailable,
        _ => false,
    };

    // === Texts ===

    private static readonly ConcurrentDictionary<string, JsonObject?> Dictionaries = new();

    [GeneratedRegex(@"\{(\w+)\}")]
    private static partial Regex Placeholder();

    /// <summary>A dictionary text with its placeholders filled in one pass (a value may itself contain braces).
    /// Unknown languages and missing keys fall back to English.</summary>
    internal static string Text(string language, string key, IReadOnlyList<(string Name, string Value)> vars)
    {
        var text = Lookup(language.Trim().ToLowerInvariant(), key) ?? Lookup("en", key) ?? key;
        return Placeholder().Replace(text, m =>
        {
            foreach (var (name, value) in vars)
                if (name == m.Groups[1].Value)
                    return value;
            return m.Value;
        });
    }

    private static string? Lookup(string language, string key) =>
        Dictionaries.GetOrAdd(language, l => DashboardServer.Translation(l + ".json") is { } json ? JsonNode.Parse(json) as JsonObject : null)
            ?[key]?.GetValue<string>();
}
