using ResourceBooking.Core.Dispatching;
using ResourceBooking.Core.Rules;
using ResourceBooking.Core.Storage;

sealed class Worker(Database db, ILogger<Worker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await db.Run(async s =>
                {
                    await new BookingDeadlineTimer(s,s).RunOnceAsync(ct);
                    var dispatcher = new BookingCheckDispatcher(s,
                        new BookingRuleRegistry([new OverlapRule(),new UserLimitRule()]),
                        new InMemoryBookingCheckReader(s),s);
                    return await dispatcher.DispatchPendingAsync(ct);
                },ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested) { logger.LogError(e,"Ошибка обработки броней"); }
            await Task.Delay(300,ct);
        }
    }
}
