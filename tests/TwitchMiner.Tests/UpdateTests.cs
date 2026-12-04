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
    [InlineData("0.0.0-local", UpdateChecker.BuildKind.Local)]
    [InlineData("0.0.0-local+abc", UpdateChecker.BuildKind.Local)]
    [InlineData("0.0.0-dev.12+abc", UpdateChecker.BuildKind.Latest)]
    [InlineData("1.2.3+abc", UpdateChecker.BuildKind.Numbered)]
    public void Build_kinds_come_from_the_version(string version, UpdateChecker.BuildKind kind) =>
        Assert.Equal(kind, UpdateChecker.Kind(version));
}
