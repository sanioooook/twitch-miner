using System.Threading.Channels;

namespace TwitchMiner.Twitch;

/// <summary>
/// One reader for console input shared by all accounts' logins. Console.ReadLine can't be cancelled,
/// so a per-login reader would stay parked and steal the next account's line.
/// </summary>
public static class ConsoleInput
{
    private static readonly Channel<string> Lines = Channel.CreateUnbounded<string>();
    private static int _started;

    public static bool TryRead(out string line)
    {
        if (!Console.IsInputRedirected && Interlocked.Exchange(ref _started, 1) == 0)
            new Thread(() =>
            {
                while (Console.ReadLine() is { } read)
                    Lines.Writer.TryWrite(read);
            }) { IsBackground = true, Name = "Console input" }.Start();
        return Lines.Reader.TryRead(out line!);
    }
}
