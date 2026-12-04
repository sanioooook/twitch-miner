using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TwitchMiner.Config;

namespace TwitchMiner.Updates;

/// <summary>A newer build on GitHub: its version (or commit for "latest" builds) and the page to get it.</summary>
public sealed record UpdateInfo(string Version, string Url);

/// <summary>
/// Looks for a newer release on GitHub every 6 hours (setting <c>checkUpdates</c>, on by default).
/// Numbered builds compare with the newest numbered release; builds of the "latest" pre-release
/// compare their commit with the one "latest" was built from. Builds from source don't check.
/// Only reads the public GitHub API; nothing about the user is sent.
/// </summary>
public sealed class UpdateChecker(IOptionsMonitor<MinerOptions> options, ILogger<UpdateChecker> logger) : BackgroundService
{
    public const string Repository = "sanioooook/twitch-miner";
    private const string ReleasesUrl = $"https://github.com/{Repository}/releases";

    private readonly HttpClient _http = CreateClient();
    private string? _announced;

    /// <summary>The newer build, or null when this one is current (or the check is off or failed).</summary>
    public UpdateInfo? Available { get; private set; }

    /// <summary>This build: "1.2.3", "0.0.0-dev.45+commit", or "0.0.0-local" from source.</summary>
    public static string CurrentVersion { get; } =
        typeof(UpdateChecker).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0-local";

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("TwitchMiner-update-check"); // GitHub requires one
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return http;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (Kind(CurrentVersion) == BuildKind.Local)
            return;
        await Task.Delay(TimeSpan.FromSeconds(30), ct); // let the start-up logs settle first
        while (!ct.IsCancellationRequested)
        {
            if (options.CurrentValue.CheckUpdates)
                await CheckAsync(ct);
            await Task.Delay(TimeSpan.FromHours(6), ct);
        }
    }

    private async Task CheckAsync(CancellationToken ct)
    {
        try
        {
            var kind = Kind(CurrentVersion);
            var url = kind == BuildKind.Latest
                ? $"https://api.github.com/repos/{Repository}/releases/tags/latest"
                : $"https://api.github.com/repos/{Repository}/releases/latest";
            using var response = await _http.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogDebug("Update check: GitHub answered {Status}", (int)response.StatusCode);
                return;
            }
            var release = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
            Available = Newer(CurrentVersion, release);
            if (Available is { } update && update.Version != _announced)
            {
                _announced = update.Version;
                logger.LogWarning("⬆️ A new version is out: {Version} ({Url}). Run the update script next to the program, " +
                                  "or download it by hand", update.Version, update.Url);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            logger.LogDebug("Update check failed: {Message}", ex.Message);
        }
    }

    public enum BuildKind { Local, Latest, Numbered }

    internal static BuildKind Kind(string version) =>
        version.Contains("-dev.", StringComparison.Ordinal) ? BuildKind.Latest
        : version.StartsWith("0.0.0-local", StringComparison.Ordinal) ? BuildKind.Local
        : BuildKind.Numbered;

    /// <summary>The update a GitHub release offers to the build <paramref name="current"/>; null if none.</summary>
    internal static UpdateInfo? Newer(string current, JsonNode? release)
    {
        if (release is null)
            return null;
        var page = release["html_url"]?.GetValue<string>() ?? ReleasesUrl;
        if (Kind(current) == BuildKind.Latest)
        {
            // "0.0.0-dev.45+<commit>": the commit of this build vs the one "latest" was built from
            var plus = current.IndexOf('+');
            var commit = plus < 0 ? "" : current[(plus + 1)..];
            var target = release["target_commitish"]?.GetValue<string>() ?? "";
            if (commit.Length < 7 || target.Length < 7 || target.StartsWith(commit, StringComparison.OrdinalIgnoreCase)
                || commit.StartsWith(target, StringComparison.OrdinalIgnoreCase))
                return null;
            return new UpdateInfo("latest (" + target[..7] + ")", page);
        }
        var tag = release["tag_name"]?.GetValue<string>();
        if (tag is null || release["prerelease"]?.GetValue<bool>() == true)
            return null;
        return Compare(tag.TrimStart('v'), current) > 0 ? new UpdateInfo(tag, page) : null;
    }

    /// <summary>Semantic version order: 1.10.0 > 1.9.0, 1.0.0 > 1.0.0-beta. Build metadata (+...) is ignored.</summary>
    internal static int Compare(string a, string b)
    {
        static (Version Number, string Pre) Split(string v)
        {
            v = v.Split('+')[0];
            var dash = v.IndexOf('-');
            var number = dash < 0 ? v : v[..dash];
            var pre = dash < 0 ? "" : v[(dash + 1)..];
            return (Version.TryParse(number.Count(c => c == '.') == 0 ? number + ".0" : number, out var parsed) ? parsed : new Version(0, 0), pre);
        }
        var (na, pa) = Split(a);
        var (nb, pb) = Split(b);
        var byNumber = na.CompareTo(nb);
        if (byNumber != 0)
            return byNumber;
        if (pa == pb)
            return 0;
        if (pa.Length == 0)
            return 1;  // a release is newer than its pre-release
        if (pb.Length == 0)
            return -1;
        return string.CompareOrdinal(pa, pb);
    }
}
