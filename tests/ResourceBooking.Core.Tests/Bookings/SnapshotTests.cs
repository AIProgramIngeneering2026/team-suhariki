using ResourceBooking.Core.Bookings;

namespace ResourceBooking.Core.Tests.Bookings;

public class SnapshotTests
{
    [Theory]
    [InlineData(BookingStatus.CheckFailed)]
    [InlineData(BookingStatus.Rejected)]
    public void test_restore_after_failed_check_preserves_snapshot(BookingStatus status)
    {
        var saved = BookingFactory.InStatus(status).Snapshot();

        var restored = Booking.Restore(saved);

        Assert.Equal(saved, restored.Snapshot());
    }
}
