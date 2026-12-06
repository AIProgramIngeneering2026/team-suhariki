using ResourceBooking.Core.Rules;

namespace ResourceBooking.Core.Tests.Rules;

public class RuleTests
{
    [Fact]
    public async Task test_overlap_when_free_passes()
    {
        var result = await new OverlapRule().CheckAsync(StubReader.Context(new StubReader()), default);

        Assert.True(result.Passed);
        Assert.Null(result.Reason);
    }

    [Fact]
    public async Task test_overlap_when_occupied_rejects()
    {
        var result = await new OverlapRule()
            .CheckAsync(StubReader.Context(new StubReader { Overlap = true }), default);

        Assert.False(result.Passed);
        Assert.Equal(RejectReason.IntervalTaken, result.Reason);
        Assert.Equal("interval_taken", result.Reason!.Value.ToApiCode());
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(5, false)]
    public async Task test_limit_for_active_count_matches_threshold(int active, bool passed)
    {
        var result = await new UserLimitRule()
            .CheckAsync(StubReader.Context(new StubReader { ActiveBookings = active }), default);

        Assert.Equal(passed, result.Passed);
        if (!passed)
            Assert.Equal(RejectReason.LimitExceeded, result.Reason);
    }

    [Fact]
    public async Task test_overlap_when_reader_fails_propagates_error()
    {
        var reader = new StubReader { Failure = new RuleUnavailableException("db down") };

        await Assert.ThrowsAsync<RuleUnavailableException>(
            () => new OverlapRule().CheckAsync(StubReader.Context(reader), default));
    }

    [Fact]
    public void test_rules_when_compared_expose_distinct_codes()
    {
        IBookingRule[] rules = [new OverlapRule(), new UserLimitRule()];

        Assert.Equal(new[] { "overlap", "user_limit" }, rules.Select(r => r.Code));
        Assert.True(rules[0].Order < rules[1].Order);
    }
}
