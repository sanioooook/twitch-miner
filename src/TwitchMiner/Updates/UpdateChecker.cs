using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TwitchMiner.Config;
using TwitchMiner.Notifications;

namespace TwitchMiner.Updates;

/// <summary>A build on GitHub: its version (or commit for "latest" builds) and its page.</summary>
public sealed record UpdateInfo(string Version, string Url);

public enum UpdateState
{
    /// <summary>No successful check yet.</summary>
    NotChecked,
    /// <summary>This build is the newest one (or newer).</summary>
    Current,
    /// <summary>GitHub has a newer build.</summary>
    Available,
    /// <summary>The release is known, but this build can't be compared with it (no commit, or not one from GitHub).</summary>
    Unknown,
}

/// <summary>A commit against the release tag, from GitHub's compare API.</summary>
/// <param name="Ahead">Commits this build has and the release doesn't.</param>
/// <param name="Behind">Commits of the release this build doesn't have.</param>
public sealed record Comparison(int Ahead, int Behind);

/// <param name="Latest">The newest build on GitHub, also when this one is current.</param>
/// <param name="CheckedAt">Time of the last successful check.</param>
/// <param name="Failed">The last check got no usable answer; the rest is from the one before.</param>
/// <param name="Comparison">Builds from source only, when GitHub knows their commit.</param>
public sealed record UpdateStatus(UpdateState State, UpdateInfo? Latest = null, DateTimeOffset? CheckedAt = null, bool Failed = false,
    Comparison? Comparison = null);

/// <summary>
/// Looks for a newer release on GitHub at start and every 6 hours (setting <c>checkUpdates</c>, on by
/// default), or when asked from the dashboard. Numbered builds compare with the newest numbered release;
/// builds of the "latest" pre-release compare their commit with the one "latest" was built from; builds
/// from source ask GitHub whether their commit already contains the newest numbered release.
/// Only reads the public GitHub API; nothing about the user is sent.
/// </summary>
public sealed class UpdateChecker(IOptionsMonitor<MinerOptions> options, Notifier notifier, ILogger<UpdateChecker> logger) : BackgroundService
{
    public const string Repository = "sanioooook/twitch-miner";
    private const string ReleasesUrl = $"https://github.com/{Repository}/releases";
    private const string ApiUrl = $"https://api.github.com/repos/{Repository}";

    private readonly HttpClient _http = CreateClient();
    private readonly SemaphoreSlim _checking = new(1, 1);
    private string? _announced;

    public UpdateStatus Status { get; private set; } = new(UpdateState.NotChecked);

    /// <summary>This build: "1.2.3+commit", "0.0.0-dev.45+commit", or "0.0.0-local+commit[.dirty]" from source.</summary>
    public static string CurrentVersion { get; } =
        typeof(UpdateChecker).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0-local";

    /// <summary>Running from the published Docker image (Dockerfile.release sets the variable).</summary>
    public static bool DockerImage { get; } = Environment.GetEnvironmentVariable("TWITCHMINER_IMAGE") == "1";

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("TwitchMiner-update-check"); // GitHub requires one
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return http;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var first = true;
        while (!ct.IsCancellationRequested)
        {
            if (options.CurrentValue.CheckUpdates)
            {
                var status = await CheckAsync(ct);
                if (first)
                    LogFirst(status);
            }
            first = false;
            await Task.Delay(TimeSpan.FromHours(6), ct);
        }
    }

    /// <summary>The start-up line next to the version; a newer build is announced by the check itself.</summary>
    private void LogFirst(UpdateStatus status)
    {
        if (status.Failed)
            logger.LogInformation("Couldn't check for updates: no answer from GitHub");
        else if (status.State == UpdateState.Current)
            logger.LogInformation("✅ {Verdict} (latest release: {Latest})", status.Comparison switch
            {
                null => "Up to date",
                { Ahead: 0 } => "Same commit as the release",
                { Ahead: var n } => $"Newer than the release by {n} commit{(n == 1 ? "" : "s")}",
            }, status.Latest?.Version);
        else if (status.State == UpdateState.Unknown)
            logger.LogInformation("Latest release: {Latest} ({Url}). This build can't be compared with it: its commit is unknown",
                status.Latest?.Version, status.Latest?.Url);
    }

    /// <summary>Asks GitHub now; simultaneous calls wait for each other.</summary>
    public async Task<UpdateStatus> CheckAsync(CancellationToken ct)
    {
        await _checking.WaitAsync(ct);
        try
        {
            var kind = Kind(CurrentVersion);
            var release = await GetAsync(kind == BuildKind.Latest ? "/releases/tags/latest" : "/releases/latest", ct);
            if (release is null)
                return Status = Status with { Failed = true };

            Comparison? comparison = null;
            if (kind == BuildKind.Local && Commit(CurrentVersion) is { } commit && release["tag_name"]?.GetValue<string>() is { } tag)
                comparison = ParseComparison(await GetAsync($"/compare/{Uri.EscapeDataString(tag)}...{commit}", ct));

            Status = Evaluate(CurrentVersion, release, comparison) with { CheckedAt = DateTimeOffset.UtcNow };
            if (Status is { State: UpdateState.Available, Latest: { } latest } && latest.Version != _announced)
            {
                _announced = latest.Version;
                logger.LogWarning("⬆️ A new version is out: {Version} ({Url}). {HowTo}", latest.Version, latest.Url,
                    HowToUpdate(kind, DockerImage));
                notifier.Send(NotificationEvent.UpdateAvailable, null, null, "n.updateAvailable", [("version", latest.Version)], latest.Url);
            }
            return Status;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException
                                   && !ct.IsCancellationRequested)
        {
            logger.LogDebug("Update check failed: {Message}", ex.Message);
            return Status = Status with { Failed = true };
        }
        finally
        {
            _checking.Release();
        }
    }

    private async Task<JsonNode?> GetAsync(string path, CancellationToken ct)
    {
        using var response = await _http.GetAsync(ApiUrl + path, ct);
        if (response.IsSuccessStatusCode)
            return JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
        logger.LogDebug("Update check: GitHub answered {Status} for {Path}", (int)response.StatusCode, path);
        return null;
    }

    internal static string HowToUpdate(BuildKind kind, bool dockerImage) => kind switch
    {
        BuildKind.Local => "This build is from source: get the new code (git pull) and build it again",
        _ when dockerImage => "Get the new image: docker compose pull, then docker compose up -d",
        _ => "Run the update script next to the program, or download it by hand",
    };

    internal static Comparison? ParseComparison(JsonNode? answer) =>
        answer?["ahead_by"]?.GetValue<int>() is { } ahead && answer["behind_by"]?.GetValue<int>() is { } behind
            ? new Comparison(ahead, behind) : null;

    /// <param name="comparison">Builds from source: this commit against the release tag, or null when GitHub
    /// doesn't know the commit.</param>
    internal static UpdateStatus Evaluate(string current, JsonNode release, Comparison? comparison)
    {
        var kind = Kind(current);
        var page = release["html_url"]?.GetValue<string>() ?? ReleasesUrl;
        var tag = release["tag_name"]?.GetValue<string>() ?? "";
        var target = release["target_commitish"]?.GetValue<string>() ?? "";
        var latest = new UpdateInfo(kind == BuildKind.Latest && target.Length >= 7 ? $"latest ({target[..7]})" : tag, page);
        var state = kind switch
        {
            BuildKind.Local => comparison switch
            {
                null => UpdateState.Unknown,
                { Behind: 0 } => UpdateState.Current,
                _ => UpdateState.Available,
            },
            BuildKind.Latest when Commit(current) is null || target.Length < 7 => UpdateState.Unknown,
            _ => Newer(current, release) is null ? UpdateState.Current : UpdateState.Available,
        };
        return new UpdateStatus(state, latest, Comparison: kind == BuildKind.Local ? comparison : null);
    }

    /// <summary>The commit a build was made from ("1.2.3+commit"), or null.</summary>
    internal static string? Commit(string version)
    {
        var plus = version.IndexOf('+');
        var commit = plus < 0 ? "" : version[(plus + 1)..].Split('.')[0];
        return commit.Length >= 7 ? commit : null;
    }

    /// <summary>Built from source with changes that are not in the commit.</summary>
    internal static bool Modified(string version) => version.EndsWith(".dirty", StringComparison.Ordinal);

    /// <summary>For people: "1.2.3 (commit abcdef1)", with "built from source" where it applies.</summary>
    internal static string Describe(string version)
    {
        var details = new List<string>();
        if (Commit(version) is { } commit)
            details.Add("commit " + commit[..7] + (Modified(version) ? " + local changes" : ""));
        if (Kind(version) == BuildKind.Local)
            details.Add("built from source");
        return version.Split('+')[0] + (details.Count > 0 ? $" ({string.Join(", ", details)})" : "");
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
