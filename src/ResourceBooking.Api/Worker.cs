using ResourceBooking.Core.Bookings;
using ResourceBooking.Core.Dispatching;
using ResourceBooking.Core.Rules;
using ResourceBooking.Core.Storage;

sealed class Worker(Database db) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var events = new JobEvents();
            var committed = false;
            try
            {
                await db.Run(async s =>
                {
                    await new BookingDeadlineTimer(s,s).RunOnceAsync(ct);
                    var dispatcher = new BookingCheckDispatcher(s,
                        new BookingRuleRegistry([new OverlapRule(),new UserLimitRule()]),
                        new InMemoryBookingCheckReader(s),s);
                    var now = s.UtcNow;
                    var pending = await s.FindAsync(b => b.Status == BookingStatus.Requested &&
                        !b.IsCheckRunning && b.Start > now, ct);
                    foreach (var booking in pending)
                        await events.Check(dispatcher, booking.Id, await s.CreationRequest(booking.Id), ct);
                    return true;
                },ct);
                committed = true;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                RequestEvents.Write("booking.poll", "failed", level: "error");
            }
            finally { events.Finish(committed); }
            await Task.Delay(300,ct);
        }
    }
}
