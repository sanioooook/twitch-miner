using Microsoft.Extensions.Logging.Abstractions;
using TwitchMiner.Mining;

namespace TwitchMiner.Tests;

public class DropsClaimerTests
{
    private static DropsClaimer Claimer() => new(null!, null!, null!, null!, NullLogger<DropsClaimer>.Instance);

    [Theory]
    [InlineData("ELIGIBLE_FOR_ALL", DropsClaimer.ClaimOutcome.Claimed)]
    [InlineData("DROP_INSTANCE_ALREADY_CLAIMED", DropsClaimer.ClaimOutcome.AlreadyClaimed)]
    [InlineData("REQUIRES_ACCOUNT_LINK", DropsClaimer.ClaimOutcome.Failed)]
    [InlineData(null, DropsClaimer.ClaimOutcome.Failed)]
    public void Claim_statuses_are_told_apart(string? status, DropsClaimer.ClaimOutcome expected) =>
        Assert.Equal(expected, DropsClaimer.Outcome(status));

    [Theory]
    [InlineData("ELIGIBLE_FOR_ALL")]
    [InlineData("DROP_INSTANCE_ALREADY_CLAIMED")] // Twitch's inventory kept listing these: claimed again every 10 min
    [InlineData("REQUIRES_ACCOUNT_LINK")]
    public void A_drop_instance_is_claimed_only_once(string status)
    {
        var claimer = Claimer();
        Assert.True(claimer.TryBegin("instance-1"));
        claimer.Finish("instance-1", status);
        Assert.False(claimer.TryBegin("instance-1"));
        Assert.True(claimer.TryBegin("instance-2"));
    }

    [Fact]
    public void Without_an_answer_the_next_round_tries_again()
    {
        var claimer = Claimer();
        Assert.True(claimer.TryBegin("instance-1"));
        claimer.Finish("instance-1", null);
        Assert.True(claimer.TryBegin("instance-1"));
    }
}
