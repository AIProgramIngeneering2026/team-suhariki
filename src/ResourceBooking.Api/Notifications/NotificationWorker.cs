namespace ResourceBooking.Api.Notifications;

internal sealed class NotificationWorker(Database db, NotificationDelivery delivery,
    ILogger<NotificationWorker> logger) : BackgroundService
{
    static async Task<Notification?> Claim(Session s)
    {
        // After a crash the gateway may already have accepted the message.
        // Do not start a fresh retry budget for an event with an unknown outcome.
        await s.Execute("""
            update notification_outbox set outcome='Unknown'
            where outcome is null and started_at < clock_timestamp() - interval '1 minute'
            """);
        var payload = await s.Scalar("""
            update notification_outbox set started_at=clock_timestamp()
            where id=(
                select id from notification_outbox
                where outcome is null and started_at is null
                order by created_at,id limit 1 for update skip locked
            )
            returning json_build_object('Id',id,'BookingId',booking_id,'UserId',user_id,
                                        'Status',event,'Reason',reason)::text
            """);
        return payload is string json ? System.Text.Json.JsonSerializer.Deserialize<Notification>(json) : null;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var item = await db.Run(Claim, ct);
                if (item != null)
                {
                    // The claim is committed. Never hold the booking lock during HTTP.
                    var result = await delivery.DeliverAsync(item, ct);
                    await db.Run(async s =>
                    {
                        await s.Execute("""
                            update notification_outbox set outcome=$2, attempts=$3
                            where id=$1 and outcome is null
                            """, item.Id, result.Outcome.ToString(), result.Attempts);
                        return true;
                    }, ct);
                    if (result.Outcome != DeliveryOutcome.Accepted)
                        logger.LogWarning("Уведомление {Id}: {Outcome}, попыток {Attempts}",
                            item.Id, result.Outcome, result.Attempts);
                    continue;
                }
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                logger.LogError(e, "Ошибка обработки очереди уведомлений");
            }
            await Task.Delay(500, ct);
        }
    }
}
