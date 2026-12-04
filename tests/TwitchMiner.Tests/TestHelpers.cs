using Microsoft.Extensions.Options;
using TwitchMiner.Config;
using TwitchMiner.Mining;

namespace TwitchMiner.Tests;

internal static class Make
{
    public static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

    /// <summary>A channel with the given state; settings are the built-in defaults unless given.</summary>
    public static Channel Channel(string login, int order = 0, bool online = false, int points = 0,
        ChannelSettings? settings = null, DateTimeOffset? onlineAt = null)
    {
        var channel = new Channel(login, "id-" + login, (settings ?? new ChannelSettings()).MergeOver(new ChannelSettings()), order)
        {
            Points = points,
        };
        if (online)
            channel.SetOnline(onlineAt ?? Now.AddMinutes(-10));
        return channel;
    }
}

/// <summary>A temporary folder deleted at the end of the test.</summary>
internal sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "twitchminer-tests-" + Guid.NewGuid().ToString("N"));

    public TempDir() => Directory.CreateDirectory(Path);

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); }
        catch (IOException) { }
    }
}

internal sealed class FixedOptions<T>(T value) : IOptionsMonitor<T>
{
    public T CurrentValue => value;
    public T Get(string? name) => value;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
}
