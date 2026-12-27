using Microsoft.Extensions.Logging;
using TwitchMiner.Twitch;

namespace TwitchMiner.Mining;

/// <summary>
/// Drop instances claimed so far, in <c>data/claimed-drops.txt</c> (one id per line). Twitch keeps listing some
/// claimed drops as unclaimed and accepts the claim again after every restart; this is how a repeat is recognized.
/// </summary>
public sealed class ClaimedDrops(MinerPaths paths, ILogger<ClaimedDrops> logger)
{
    private readonly Lock _lock = new();
    private HashSet<string>? _ids;

    private string FilePath => Path.Combine(paths.DataDir, "claimed-drops.txt");

    /// <returns>True if this instance is new.</returns>
    public bool Add(string instanceId)
    {
        lock (_lock)
        {
            try
            {
                _ids ??= File.Exists(FilePath) ? [.. File.ReadAllLines(FilePath)] : [];
                if (!_ids.Add(instanceId))
                    return false;
                Directory.CreateDirectory(paths.DataDir);
                File.AppendAllText(FilePath, instanceId + "\n");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug("{File} can't be used: {Message}", FilePath, ex.Message);
            }
            return true;
        }
    }
}
