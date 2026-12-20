using ResourceBooking.Api.Notifications;
using ResourceBooking.Core.Bookings;
using ResourceBooking.Core.Dispatching;

// One batch corresponds to one DB transaction. Publish results only after COMMIT.
internal sealed class JobEvents
{
    readonly Dictionary<Guid, (Guid? request, DispatchResult? result)> pending = new();

    public async Task Check(BookingCheckDispatcher dispatcher, Guid id, Guid? request, CancellationToken ct)
    {
        pending.Add(id, (request, null));
        RequestEvents.Write("booking.check.started", "started", id, request);
        var result = await dispatcher.DispatchAsync(id, ct);
        pending[id] = (request, result);
    }

    public void Finish(bool committed)
    {
        foreach (var (id, (request, result)) in pending)
        {
            // Dispatcher.Detail can contain an exception message. Only emit known codes.
            var outcome = !committed || result == null ? "commit_unconfirmed" : result.Outcome switch
            {
                DispatchOutcome.FailedWillRetry => "failed_will_retry",
                DispatchOutcome.Unavailable => "unavailable",
                DispatchOutcome.DeadlinePassed => "deadline_passed",
                DispatchOutcome.ResultDiscarded => "result_discarded",
                _ => result.Status.ToApiCode()
            };
            RequestEvents.Write("booking.check.finished", outcome, id, request,
                outcome == "confirmed" ? "info" : "warning");
        }
    }

    public static void Delivered(Notification item, DeliveryResult result) =>
        RequestEvents.Write("notification.finished", result.Outcome.ToString(), item.BookingId,
            item.CreationRequestId, result.Outcome == DeliveryOutcome.Accepted ? "info" : "warning",
            result.Attempts);
}
