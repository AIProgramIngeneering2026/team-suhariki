using ResourceBooking.Core.Bookings;

namespace ResourceBooking.Core.Tests.Dispatching;

public class TimerBoundaryTests
{
    [Theory]
    [InlineData(-1, BookingStatus.Requested, 0)]
    [InlineData(0, BookingStatus.TimedOut, 1)]
    [InlineData(1, BookingStatus.TimedOut, 1)]
    public async Task test_timer_around_start_applies_timeout_once(
        int offsetTicks, BookingStatus expected, int changes)
    {
        var core = new TestCore();
        var booking = await core.AddRequestedAsync();
        core.Clock.UtcNow = booking.Start.AddTicks(offsetTicks);

        var first = await core.Timer.RunOnceAsync();
        var second = await core.Timer.RunOnceAsync();

        Assert.Equal(changes, first);
        Assert.Equal(0, second);
        Assert.Equal(expected, booking.Status);
    }
}
