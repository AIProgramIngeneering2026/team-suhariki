using ResourceBooking.Core.Bookings;
using ResourceBooking.Core.Dispatching;
using ResourceBooking.Core.Rules;
using ResourceBooking.Core.Storage;
using ResourceBooking.Core.Tests.Bookings;

namespace ResourceBooking.Core.Tests.Dispatching;

public class DispatcherTests
{
    [Fact]
    public async Task test_dispatch_when_available_confirms_booking()
    {
        var core = new TestCore();
        var booking = await core.AddRequestedAsync();

        var result = await core.Dispatcher.DispatchAsync(booking.Id);

        Assert.Equal(DispatchOutcome.Confirmed, result.Outcome);
        Assert.Equal(BookingStatus.Confirmed, booking.Status);

        core.Clock.UtcNow = booking.Start.AddMinutes(5);
        await core.Bookings.UpdateAsync(booking.Id, b => { b.CheckIn(); return 0; });
        Assert.Equal(BookingStatus.Used, booking.Status);
    }

    [Fact]
    public async Task test_dispatch_when_overlapping_records_rejection()
    {
        var core = new TestCore();
        var resource = Guid.NewGuid();
        await core.AddConfirmedAsync(resourceId: resource);
        var booking = await core.AddRequestedAsync(resourceId: resource,
            start: BookingFactory.Start.AddMinutes(30), end: BookingFactory.End.AddMinutes(30));

        var result = await core.Dispatcher.DispatchAsync(booking.Id);

        Assert.Equal(DispatchOutcome.Rejected, result.Outcome);
        Assert.Equal(BookingStatus.Rejected, booking.Status);
        Assert.Equal("interval_taken", booking.RejectReasonCode);
    }

    [Fact]
    public async Task test_dispatch_when_adjacent_confirms_booking()
    {
        var core = new TestCore();
        var resource = Guid.NewGuid();
        await core.AddConfirmedAsync(resourceId: resource);
        var booking = await core.AddRequestedAsync(resourceId: resource,
            start: BookingFactory.End, end: BookingFactory.End.AddHours(1));

        var result = await core.Dispatcher.DispatchAsync(booking.Id);

        Assert.Equal(DispatchOutcome.Confirmed, result.Outcome);
    }

    [Fact]
    public async Task test_dispatch_at_user_limit_rejects_booking()
    {
        var core = new TestCore();
        var user = Guid.NewGuid();
        for (var i = 0; i < 3; i++)
            await core.AddConfirmedAsync(userId: user);
        var booking = await core.AddRequestedAsync(userId: user);

        await core.Dispatcher.DispatchAsync(booking.Id);

        Assert.Equal("limit_exceeded", booking.RejectReasonCode);
    }

    [Fact]
    public async Task test_dispatch_after_three_crashes_fails_job()
    {
        var crashing = new CrashingRule();
        var core = new TestCore(crashing, new OverlapRule());
        var booking = await core.AddRequestedAsync();

        var first = await core.Dispatcher.DispatchAsync(booking.Id);
        var second = await core.Dispatcher.DispatchAsync(booking.Id);
        var third = await core.Dispatcher.DispatchAsync(booking.Id);

        Assert.Equal(DispatchOutcome.FailedWillRetry, first.Outcome);
        Assert.Equal(DispatchOutcome.FailedWillRetry, second.Outcome);
        Assert.Equal(DispatchOutcome.CheckFailed, third.Outcome);
        Assert.Equal(BookingStatus.CheckFailed, booking.Status);
        Assert.Contains("crashing", booking.LastCheckError);
        Assert.Equal(3, crashing.Calls);
        await Assert.ThrowsAsync<InvalidTransitionException>(() => core.Dispatcher.DispatchAsync(booking.Id));
    }

    [Fact]
    public async Task test_dispatch_when_unavailable_keeps_retry_budget()
    {
        var core = new TestCore(new UnavailableRule());
        var booking = await core.AddRequestedAsync();

        var result = await core.Dispatcher.DispatchAsync(booking.Id);

        Assert.Equal(DispatchOutcome.Unavailable, result.Outcome);
        Assert.Equal(BookingStatus.Requested, booking.Status);
        Assert.False(booking.IsCheckRunning);
        Assert.Equal(0, booking.FailedChecks);
    }

    [Fact]
    public async Task test_dispatch_with_custom_rule_applies_rule()
    {
        var core = new TestCore(new OverlapRule(), new MaxDurationRule(TimeSpan.FromMinutes(30)));
        var booking = await core.AddRequestedAsync();

        var result = await core.Dispatcher.DispatchAsync(booking.Id);

        Assert.Equal(DispatchOutcome.Rejected, result.Outcome);
        Assert.Equal("outside_availability", booking.RejectReasonCode);
    }

    [Fact]
    public async Task test_dispatch_at_start_skips_tool()
    {
        var gate = new GateRule();
        var core = new TestCore(gate);
        var booking = await core.AddRequestedAsync();
        core.Clock.UtcNow = booking.Start;

        var result = await core.Dispatcher.DispatchAsync(booking.Id);

        Assert.Equal(DispatchOutcome.DeadlinePassed, result.Outcome);
        Assert.Equal(0, gate.Calls);
        Assert.False(booking.IsCheckRunning);
    }

    [Fact]
    public async Task test_dispatch_when_missing_reports_not_found()
    {
        var core = new TestCore();

        var error = await Assert.ThrowsAsync<BookingNotFoundException>(
            () => core.Dispatcher.DispatchAsync(Guid.NewGuid()));
        Assert.Equal("booking_not_found", error.Code);
    }

    [Fact]
    public async Task test_timer_expires_booking_once_at_end()
    {
        var core = new TestCore();
        var booking = await core.AddConfirmedAsync();
        core.Clock.UtcNow = booking.End.AddTicks(-1);

        Assert.Equal(0, await core.Timer.RunOnceAsync());
        Assert.Equal(BookingStatus.Confirmed, booking.Status);

        core.Clock.UtcNow = booking.End;

        Assert.Equal(1, await core.Timer.RunOnceAsync());
        Assert.Equal(BookingStatus.Expired, booking.Status);
        Assert.Equal(0, await core.Timer.RunOnceAsync());
    }
}
