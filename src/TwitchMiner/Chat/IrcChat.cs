using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;
using TwitchMiner.Config;
using TwitchMiner.Mining;
using TwitchMiner.Notifications;
using TwitchMiner.Twitch;

namespace TwitchMiner.Chat;

/// <summary>
/// Sits in channels' IRC chats (read only, never writes a message), as the Python miner does: being in chat
/// counts as an active viewer for some channel features. Which chats to join follows each channel's
/// <see cref="ChannelSettings.Chat"/> setting and its live status, checked every 30 seconds.
/// Messages that mention the account are logged.
/// </summary>
public sealed class IrcChat(AuthService auth, ChannelRegistry registry, AccountNotifier notifier, ILogger<IrcChat> logger)
{
    private const string Host = "irc.chat.twitch.tv";
    private const int Port = 6697;
    private static readonly TimeSpan SyncInterval = TimeSpan.FromSeconds(30);

    public async Task RunAsync(CancellationToken ct)
    {
        var backoff = TimeSpan.FromSeconds(5);
        while (!ct.IsCancellationRequested)
        {
            if (!registry.All.Any(c => Wanted(c)))
            {
                await Task.Delay(SyncInterval, ct);
                continue;
            }
            var started = DateTimeOffset.UtcNow;
            try
            {
                await SessionAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogDebug("Chat connection lost: {Message}", ex.Message);
            }
            backoff = DateTimeOffset.UtcNow - started > TimeSpan.FromMinutes(5)
                ? TimeSpan.FromSeconds(5)
                : TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 300));
            await Task.Delay(backoff, ct);
        }
    }

    internal static bool Wanted(Channel channel) => channel.Settings.Chat switch
    {
        ChatPresence.Always => true,
        ChatPresence.Online => channel.IsOnline,
        ChatPresence.Offline => !channel.IsOnline,
        _ => false,
    };

    private async Task SessionAsync(CancellationToken ct)
    {
        var state = auth.State;
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(Host, Port, ct);
        await using var tls = new SslStream(tcp.GetStream());
        await tls.AuthenticateAsClientAsync(Host);
        using var reader = new StreamReader(tls, new UTF8Encoding(false));
        await using var writer = new StreamWriter(tls, new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };

        await writer.WriteLineAsync($"PASS oauth:{state.AccessToken}");
        await writer.WriteLineAsync($"NICK {state.Login}");

        var joined = new HashSet<string>();
        using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sync = Task.Run(async () =>
        {
            try
            {
                while (!session.Token.IsCancellationRequested)
                {
                    var wanted = registry.All.Where(Wanted).Select(c => c.Login).ToHashSet();
                    foreach (var login in wanted.Except(joined).ToList())
                    {
                        await writer.WriteLineAsync($"JOIN #{login}");
                        lock (joined) joined.Add(login);
                        logger.LogInformation("💬 Joined {Login}'s chat", login);
                        await Task.Delay(TimeSpan.FromMilliseconds(600), session.Token);
                    }
                    foreach (var login in joined.Except(wanted).ToList())
                    {
                        await writer.WriteLineAsync($"PART #{login}");
                        lock (joined) joined.Remove(login);
                        logger.LogInformation("💬 Left {Login}'s chat", login);
                    }
                    if (wanted.Count == 0)
                    {
                        // Nothing to sit in: hang up, RunAsync reconnects when a chat is wanted again
                        tcp.Close();
                        return;
                    }
                    await Task.Delay(SyncInterval, session.Token);
                }
            }
            catch (Exception) when (session.IsCancellationRequested) { }
            catch (Exception ex)
            {
                logger.LogDebug("Chat sync stopped: {Message}", ex.Message);
                tcp.Close();
            }
        }, session.Token);

        try
        {
            var welcomed = false;
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (line.StartsWith("PING", StringComparison.Ordinal))
                {
                    await writer.WriteLineAsync("PONG" + line[4..]);
                    continue;
                }
                var parts = line.Split(' ', 4);
                if (parts.Length < 2)
                    continue;
                switch (parts[1])
                {
                    case "001" when !welcomed:
                        welcomed = true;
                        logger.LogDebug("Chat connected as {Login}", state.Login);
                        break;
                    case "NOTICE" when line.Contains("Login authentication failed", StringComparison.OrdinalIgnoreCase):
                        logger.LogWarning("Chat login failed, the token isn't accepted by IRC");
                        return;
                    case "RECONNECT":
                        logger.LogDebug("Chat server asked to reconnect");
                        return;
                    case "PRIVMSG" when parts.Length == 4:
                        LogMention(parts[0], parts[2], parts[3], state.Login);
                        break;
                }
            }
        }
        finally
        {
            await session.CancelAsync();
            try { await sync; } catch { /* already logged */ }
            if (joined.Count > 0)
                logger.LogDebug("Chat disconnected from {Count} channels", joined.Count);
        }
    }

    /// <summary>":nick!nick@nick.tmi.twitch.tv PRIVMSG #channel :text" → logs it if the text mentions us.</summary>
    private void LogMention(string prefix, string target, string rest, string login)
    {
        if (ParseMention(prefix, target, rest, login) is not { } mention)
            return;
        logger.LogInformation("💬 {From} in {Channel}: {Text}", mention.From, mention.Channel, mention.Text);
        notifier.Send(NotificationEvent.ChatMention, mention.Channel, "n.chatMention",
            [("from", mention.From), ("channel", mention.Channel)], mention.Text);
    }

    /// <summary>A PRIVMSG that names <paramref name="login"/> as a whole word (not inside a longer name),
    /// sent by someone else; null otherwise.</summary>
    internal static (string From, string Channel, string Text)? ParseMention(string prefix, string target, string rest, string login)
    {
        var text = rest.StartsWith(':') ? rest[1..] : rest;
        if (!System.Text.RegularExpressions.Regex.IsMatch(text, $@"(?<!\w){System.Text.RegularExpressions.Regex.Escape(login)}(?!\w)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            return null;
        var from = prefix.TrimStart(':').Split('!')[0];
        if (from.Equals(login, StringComparison.OrdinalIgnoreCase))
            return null;
        return (from, target.TrimStart('#'), text);
    }
}
