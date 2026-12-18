using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace TwitchMiner.Logging;

/// <summary>
/// Compact console output for watching the miner live, in the spirit of the Python miner's
/// colored console: <c>22:18:51  Drops     Farming Zenless Zone Zero ... on anddriuu</c>.
/// <list type="bullet">
/// <item>the whole message is colored by event (online green, offline red, points cyan, drops yellow, ...),
///   decided by the emoji the message starts with;</item>
/// <item>emoji can be turned off with <c>"console": { "emoji": false }</c> in the config (read live, so a
///   config save applies at once): without them the columns line up exactly;</item>
/// <item>long lines wrap at a space and go on under the start of the text, so the columns stay clean;</item>
/// <item>exceptions show only their message.</item>
/// </list>
/// The file log (<see cref="FileLoggerProvider"/>) keeps everything: emoji, Debug, categories, stack traces.
/// </summary>
[ProviderAlias("Console")]
public sealed partial class PrettyConsoleLoggerProvider(Func<bool> showEmoji) : ILoggerProvider
{
    private const string Reset = "\e[0m";
    private const string Dim = "\e[90m";
    private const string Red = "\e[91m";
    private const string Green = "\e[92m";
    private const string Yellow = "\e[93m";
    private const string Blue = "\e[94m";
    private const string Magenta = "\e[95m";
    private const string Cyan = "\e[96m";
    private const string DarkYellow = "\e[33m";
    private const string BoldGreen = "\e[1;92m";
    private const int PrefixWidth = 8 + 2 + 8 + 2; // "HH:mm:ss  Area      "

    private readonly Lock _lock = new();
    private readonly bool _colors = !Console.IsOutputRedirected && Environment.GetEnvironmentVariable("NO_COLOR") is null
                                    && EnableVirtualTerminal();

    /// <summary>
    /// Windows consoles ignore ANSI color codes until the program turns on VT processing for its
    /// output handle (.NET's own console logger and Python's colorama do the same).
    /// </summary>
    private static bool EnableVirtualTerminal()
    {
        if (!OperatingSystem.IsWindows())
            return true;
        const int stdOutputHandle = -11;
        const uint enableVirtualTerminalProcessing = 0x0004;
        var handle = GetStdHandle(stdOutputHandle);
        return GetConsoleMode(handle, out var mode)
               && ((mode & enableVirtualTerminalProcessing) != 0 || SetConsoleMode(handle, mode | enableVirtualTerminalProcessing));
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern nint GetStdHandle(int nStdHandle);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool GetConsoleMode(nint hConsoleHandle, out uint lpMode);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool SetConsoleMode(nint hConsoleHandle, uint dwMode);

    /// <summary>Pictographs, dingbats, misc symbols, variation selectors and joiners; keeps arrows and CJK.</summary>
    [GeneratedRegex(@"\p{Cs}|[⌀-⏿①-⓿■-➿⤀-⯿〰〽㊗㊙️‍⃣]")]
    private static partial Regex EmojiRegex();

    [GeneratedRegex(@" {2,}")]
    private static partial Regex SpacesRegex();

    public ILogger CreateLogger(string categoryName)
    {
        var (account, category) = Accounts.AccountTags.Split(categoryName);
        return new PrettyLogger(this, account, Area(category));
    }

    private const int TagWidth = 14;
    private static readonly string[] TagColors = ["\e[38;5;141m", "\e[38;5;80m", "\e[38;5;215m", "\e[38;5;211m", "\e[38;5;149m", "\e[38;5;117m"];

    /// <summary>"login        " column, only when several accounts run in this console.</summary>
    private static (string Plain, string Colored) Tag(string? account)
    {
        if (!Accounts.AccountTags.Multiple)
            return ("", "");
        var info = Accounts.AccountTags.Get(account);
        var text = info is null ? "" : info.Value.Label.Length > TagWidth - 2 ? info.Value.Label[..(TagWidth - 3)] + "…" : info.Value.Label;
        var plain = text.PadRight(TagWidth);
        var color = info is null ? Dim : TagColors[info.Value.Index % TagColors.Length];
        return (plain, color + plain + Reset);
    }

    public void Dispose() { }

    /// <summary>Short area names for the console (the file log keeps the class name).</summary>
    internal static string Area(string category)
    {
        var name = category[(category.LastIndexOf('.') + 1)..];
        return name switch
        {
            "AuthService" => "Login",
            "MinerWorker" => "Miner",
            "ChannelManager" => "Channels",
            "WatchLoop" => "Watch",
            "PubSubHandler" => "Events",
            "DropsHunter" or "DropsClaimer" => "Drops",
            "PubSubPool" or "PubSubConnection" => "PubSub",
            "GqlClient" or "TwitchApi" => "Twitch",
            "HlsPlayback" or "SpadeReporter" => "Video",
            _ => name.Length > 8 ? name[..8] : name,
        };
    }

    /// <summary>Message color by the event emoji it starts with.</summary>
    internal static string EventColor(string message)
    {
        if (message.StartsWith("🥳")) return Green;       // went online
        if (message.StartsWith("😴")) return Red;         // went offline
        if (message.StartsWith("🚀")) return Cyan;        // points earned
        if (message.StartsWith("🎁") || message.StartsWith("🎥")) return DarkYellow; // bonus, moment
        if (message.StartsWith("🎭")) return Magenta;     // raid
        if (message.StartsWith("👀")) return Blue;        // watching
        if (message.StartsWith("📦")) return BoldGreen;   // drop claimed
        if (message.StartsWith("🏆")) return BoldGreen;   // prediction won
        if (message.StartsWith("💸")) return Red;         // prediction lost
        if (message.StartsWith("🍀") || message.StartsWith("🔮")) return Magenta; // predictions
        if (message.StartsWith("💬")) return Blue;        // chat
        if (message.StartsWith("🎯") || message.StartsWith("⏳") || message.StartsWith("📅")) return Yellow; // drops
        return "";
    }

    private void Write(LogLevel level, string? account, string area, string message, Exception? exception)
    {
        var tag = Tag(account);
        var prefixWidth = PrefixWidth + tag.Plain.Length;
        if (exception is not null)
            message += $" ({exception.GetType().Name}: {exception.Message})";

        var color = level switch
        {
            LogLevel.Warning => Yellow,
            >= LogLevel.Error => Red,
            _ => EventColor(message),
        };
        var label = level switch
        {
            LogLevel.Warning => "WARN  ",
            >= LogLevel.Error => "ERROR ",
            _ => "",
        };

        // Without emoji: cut them out and tidy the spaces they leave (keeping the login link's indentation)
        var lines = message.Split('\n');
        if (!showEmoji())
            for (var i = 0; i < lines.Length; i++)
            {
                var clean = EmojiRegex().Replace(lines[i], " "); // a space, so "ZERO🟥HOY" doesn't glue
                lines[i] = i == 0 ? SpacesRegex().Replace(clean, " ").Trim() : clean.TrimEnd();
            }
        var width = WindowWidth();
        var rows = new List<string>();
        for (var i = 0; i < lines.Length; i++)
        {
            // The first line goes on after "WARN  "; later ones (the login link) keep their own indentation
            var indent = i == 0 ? label.Length : lines[i].Length - lines[i].TrimStart(' ').Length;
            var pieces = Wrap(lines[i][(i == 0 ? 0 : indent)..], width == 0 ? 0 : width - prefixWidth - 1 - indent);
            for (var p = 0; p < pieces.Count; p++)
                rows.Add(i == 0 && p == 0 ? pieces[p] : new string(' ', indent) + pieces[p]);
        }
        message = string.Join("\n" + new string(' ', prefixWidth), rows);

        var time = DateTime.Now.ToString("HH:mm:ss");
        var line = _colors
            ? $"{Dim}{time}{Reset}  {tag.Colored}{Dim}{area,-8}{Reset}  {color}{label}{message}{(color.Length > 0 ? Reset : "")}"
            : $"{time}  {tag.Plain}{area,-8}  {label}{message}";

        lock (_lock)
            Console.Out.WriteLine(line);
    }

    /// <summary>The console width, or 0 (no limit) when the output goes to a file or pipe.</summary>
    private static int WindowWidth()
    {
        try { return Console.IsOutputRedirected ? 0 : Console.WindowWidth; }
        catch (IOException) { return 0; }
    }

    /// <summary>Splits <paramref name="text"/> into pieces of at most <paramref name="room"/> columns, at spaces
    /// where it can (a long link is split where it must). Below 20 columns it isn't worth it: no split.</summary>
    internal static List<string> Wrap(string text, int room)
    {
        var pieces = new List<string>();
        var rest = text;
        while (room >= 20 && DisplayWidth(rest) > room)
        {
            var fit = 0;
            for (var used = 0; fit < rest.Length && used + CharWidth(rest[fit]) <= room; fit++)
                used += CharWidth(rest[fit]);
            if (fit > 0 && char.IsHighSurrogate(rest[fit - 1]))
                fit--; // don't split an emoji
            var space = rest.LastIndexOf(' ', fit);
            var cut = space > room / 3 ? space : fit;
            pieces.Add(rest[..cut].TrimEnd());
            rest = rest[cut..].TrimStart();
        }
        pieces.Add(rest);
        return pieces;
    }

    internal static int DisplayWidth(string text) => text.Sum(CharWidth);

    /// <summary>CJK and fullwidth characters take two columns in the terminal.</summary>
    private static int CharWidth(char c) =>
        c is >= 'ᄀ' and <= 'ᅟ' or >= '⺀' and <= '꓏' or >= '가' and <= '힣'
            or >= '豈' and <= '﫿' or >= '︰' and <= '﹏' or >= '＀' and <= '｠'
            or >= '￠' and <= '￦' ? 2 : 1;

    private sealed class PrettyLogger(PrettyConsoleLoggerProvider provider, string? account, string area) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
                provider.Write(logLevel, account, area, formatter(state, exception), exception);
        }
    }
}
