namespace ResourceBooking.Api.Notifications;

public sealed record DeliveryResult(DeliveryOutcome Outcome, int Attempts);

public sealed class NotificationDelivery(NotificationAdapter adapter)
{
    public TimeSpan AttemptTimeout { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan TotalTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromMilliseconds(100);
    const int MaxAttempts = 3;

    public async Task<DeliveryResult> DeliverAsync(Notification item, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TotalTimeout);
        var attempts = 0;
        try
        {
            while (true)
            {
                budget.Token.ThrowIfCancellationRequested();
                attempts++;
                DeliveryOutcome outcome;
                using (var attempt = CancellationTokenSource.CreateLinkedTokenSource(budget.Token))
                {
                    attempt.CancelAfter(AttemptTimeout);
                    try
                    {
                        outcome = await adapter.SendOnceAsync(item, attempt.Token);
                        attempt.Token.ThrowIfCancellationRequested();
                    }
                    catch (OperationCanceledException) when (!budget.IsCancellationRequested)
                    {
                        outcome = DeliveryOutcome.Timeout;
                    }
                }
                budget.Token.ThrowIfCancellationRequested();
                if (attempts == MaxAttempts ||
                    outcome is not (DeliveryOutcome.Unavailable or DeliveryOutcome.Timeout))
                    return new(outcome, attempts);

                // Reuse the same event key and payload, including after a lost response.
                await Task.Delay(RetryDelay, budget.Token);
            }
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return new(DeliveryOutcome.Timeout, attempts);
        }
    }
}
