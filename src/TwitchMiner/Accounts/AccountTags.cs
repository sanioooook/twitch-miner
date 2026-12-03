using System.Collections.Concurrent;

namespace TwitchMiner.Accounts;

/// <summary>
/// Which account a log line belongs to. Every account's loggers get the category
/// <c>"{key}::{real category}"</c>; the console and file providers split it and print the account's
/// label (its Twitch login once known) in front of the line, but only when more than one account runs.
/// </summary>
public static class AccountTags
{
    private const string Separator = "::";
    private static readonly ConcurrentDictionary<string, (string Label, int Index)> Labels = new();

    public static bool Multiple => Labels.Count > 1;

    public static void Register(string key, string label) =>
        Labels.AddOrUpdate(key, _ => (label, Labels.Count), (_, old) => (label, old.Index));

    public static void Unregister(string key) => Labels.TryRemove(key, out _);

    public static string Category(string key, string category) => key + Separator + category;

    public static (string? Key, string Category) Split(string category)
    {
        var i = category.IndexOf(Separator, StringComparison.Ordinal);
        return i < 0 ? (null, category) : (category[..i], category[(i + Separator.Length)..]);
    }

    /// <summary>Label and a stable per-account index (for a color), or null for shared loggers.</summary>
    public static (string Label, int Index)? Get(string? key) =>
        key is not null && Labels.TryGetValue(key, out var value) ? value : null;
}
