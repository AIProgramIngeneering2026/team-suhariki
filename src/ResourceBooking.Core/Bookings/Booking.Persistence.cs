namespace ResourceBooking.Core.Bookings;

public sealed partial class Booking
{
    public BookingSnapshot Snapshot() => new(Id, UserId, ResourceId, Start, End, Status,
        RejectReasonCode, IsCheckRunning, CheckAttempt, FailedChecks, LastCheckError);

    public static Booking Restore(BookingSnapshot s) => new(s.Id, s.UserId, s.ResourceId, s.Start, s.End)
    {
        Status = s.Status, RejectReasonCode = s.RejectReasonCode, IsCheckRunning = s.IsCheckRunning,
        CheckAttempt = s.CheckAttempt, FailedChecks = s.FailedChecks, LastCheckError = s.LastCheckError
    };
}

public sealed record BookingSnapshot(Guid Id, Guid UserId, Guid ResourceId, DateTimeOffset Start,
    DateTimeOffset End, BookingStatus Status, string? RejectReasonCode, bool IsCheckRunning,
    int CheckAttempt, int FailedChecks, string? LastCheckError);
