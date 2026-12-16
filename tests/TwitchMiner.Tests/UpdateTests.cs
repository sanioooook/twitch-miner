using System.Text.Json.Nodes;
using TwitchMiner.Updates;

namespace TwitchMiner.Tests;

public class UpdateTests
{
    private static JsonNode Release(string tag, string commit = "abcdef1234567890", bool prerelease = false) =>
        new JsonObject
        {
            ["tag_name"] = tag,
            ["target_commitish"] = commit,
            ["prerelease"] = prerelease,
            ["html_url"] = "https://github.com/x/y/releases/tag/" + tag,
        };

    [Theory]
    [InlineData("1.2.4", "1.2.3", 1)]
    [InlineData("1.10.0", "1.9.0", 1)]   // numbers, not text
    [InlineData("1.0.0", "1.0.0-beta", 1)]
    [InlineData("0.1.0-beta", "0.1.0", -1)]
    [InlineData("1.0.0", "1.0.0+abc", 0)] // the commit doesn't count
    [InlineData("2", "1.9.9", 1)]
    public void Versions_compare_like_semver(string a, string b, int sign) =>
        Assert.Equal(sign, Math.Sign(UpdateChecker.Compare(a, b)));

    [Fact]
    public void A_numbered_build_is_offered_a_newer_release()
    {
        var update = UpdateChecker.Newer("0.1.0+abc", Release("v0.2.0"));
        Assert.Equal("v0.2.0", update?.Version);
        Assert.Contains("v0.2.0", update!.Url);
        Assert.Null(UpdateChecker.Newer("0.2.0+abc", Release("v0.2.0")));
        Assert.Null(UpdateChecker.Newer("0.3.0+abc", Release("v0.2.0")));
    }

    [Fact]
    public void Pre_releases_are_not_offered_to_numbered_builds() =>
        Assert.Null(UpdateChecker.Newer("0.1.0", Release("v0.2.0-beta", prerelease: true)));

    [Fact]
    public void A_latest_build_compares_commits()
    {
        Assert.Null(UpdateChecker.Newer("0.0.0-dev.5+abcdef1234567890", Release("latest", "abcdef1234567890")));
        var update = UpdateChecker.Newer("0.0.0-dev.5+abcdef1234567890", Release("latest", "9999999888888"));
        Assert.Equal("latest (9999999)", update?.Version);
        // Without a known commit there is nothing to compare
        Assert.Null(UpdateChecker.Newer("0.0.0-dev.5", Release("latest", "9999999888888")));
    }

    [Theory]
    [InlineData("""{"ahead_by":0,"behind_by":0}""", UpdateState.Current)]
    [InlineData("""{"ahead_by":3,"behind_by":0}""", UpdateState.Current)]
    [InlineData("""{"ahead_by":0,"behind_by":5}""", UpdateState.Available)]
    [InlineData("""{"ahead_by":3,"behind_by":5}""", UpdateState.Available)]
    [InlineData("null", UpdateState.Unknown)]   // GitHub doesn't know the commit
    public void A_build_from_source_goes_by_its_commit(string comparison, UpdateState state)
    {
        var status = UpdateChecker.Evaluate("0.0.0-local+abcdef1234567890", Release("v0.2.0"),
            UpdateChecker.ParseComparison(JsonNode.Parse(comparison)));
        Assert.Equal(state, status.State);
        Assert.Equal("v0.2.0", status.Latest?.Version);
    }

    [Theory]
    [InlineData("0.2.0+abcdef1234567890", "v0.2.0", UpdateState.Current, "v0.2.0")]
    [InlineData("0.1.0+abcdef1234567890", "v0.2.0", UpdateState.Available, "v0.2.0")]
    [InlineData("0.0.0-dev.5+abcdef1234567890", "latest", UpdateState.Current, "latest (abcdef1)")]
    [InlineData("0.0.0-dev.5+9999999888888", "latest", UpdateState.Available, "latest (abcdef1)")]
    [InlineData("0.0.0-dev.5", "latest", UpdateState.Unknown, "latest (abcdef1)")]
    public void The_latest_release_is_known_even_when_up_to_date(string current, string tag, UpdateState state, string latest)
    {
        var status = UpdateChecker.Evaluate(current, Release(tag), null);
        Assert.Equal(state, status.State);
        Assert.Equal(latest, status.Latest?.Version);
    }

    [Theory]
    [InlineData("1.2.3+abcdef1234567890", "1.2.3 (commit abcdef1)")]
    [InlineData("0.0.0-local+abcdef1234567890", "0.0.0-local (commit abcdef1, built from source)")]
    [InlineData("0.0.0-local+abcdef1234567890.dirty", "0.0.0-local (commit abcdef1 + local changes, built from source)")]
    [InlineData("0.0.0-local", "0.0.0-local (built from source)")]
    [InlineData("1.2.3", "1.2.3")]
    public void The_version_is_described_with_its_commit(string version, string text) =>
        Assert.Equal(text, UpdateChecker.Describe(version));

    [Fact]
    public void The_dashboard_gets_both_versions()
    {
        var json = Dashboard.DashboardServer.Update("0.0.0-local+abcdef1234567890.dirty",
            new UpdateStatus(UpdateState.Current, new UpdateInfo("v0.2.0", "https://x/"), Comparison: new Comparison(3, 0)), automatic: false);
        Assert.True(json["modified"]?.GetValue<bool>());
        Assert.Equal(3, json["ahead"]?.GetValue<int>());
        Assert.Equal(0, json["behind"]?.GetValue<int>());
        Assert.Equal("0.0.0-local", json["current"]?.GetValue<string>());
        Assert.Equal("abcdef1", json["commit"]?.GetValue<string>());
        Assert.Equal("v0.2.0", json["latest"]?.GetValue<string>());
        Assert.Equal("Current", json["state"]?.GetValue<string>());
        Assert.True(json["source"]?.GetValue<bool>());
        Assert.False(json["automatic"]?.GetValue<bool>());
    }

    [Theory]
    [InlineData("0.0.0-local", UpdateChecker.BuildKind.Local)]
    [InlineData("0.0.0-local+abc", UpdateChecker.BuildKind.Local)]
    [InlineData("0.0.0-dev.12+abc", UpdateChecker.BuildKind.Latest)]
    [InlineData("1.2.3+abc", UpdateChecker.BuildKind.Numbered)]
    public void Build_kinds_come_from_the_version(string version, UpdateChecker.BuildKind kind) =>
        Assert.Equal(kind, UpdateChecker.Kind(version));

    [Theory]
    [InlineData(UpdateChecker.BuildKind.Numbered, false, "update script")]
    [InlineData(UpdateChecker.BuildKind.Numbered, true, "docker compose pull")]
    [InlineData(UpdateChecker.BuildKind.Latest, true, "docker compose pull")]
    [InlineData(UpdateChecker.BuildKind.Local, true, "git pull")]
    public void The_log_says_how_to_update_this_kind_of_build(UpdateChecker.BuildKind kind, bool dockerImage, string hint) =>
        Assert.Contains(hint, UpdateChecker.HowToUpdate(kind, dockerImage));
}
