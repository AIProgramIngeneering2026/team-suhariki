using System.Diagnostics;
using System.Text.Json;
using ResourceBooking.Api.Notifications;
using ResourceBooking.Core.Bookings;

namespace ResourceBooking.Notifications.Tests;

public class DeliveryTests
{
    static Notification Event() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "confirmed", null);

    [Fact]
    public async Task Rejection_sends_booking_owner_and_reason_and_records_acceptance()
    {
        var now = DateTimeOffset.UtcNow;
        var booking = Booking.Create(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            now.AddHours(1), now.AddHours(2), now);
        booking.Reject(booking.BeginCheck(), "overlap");
        var item = new Notification(Guid.NewGuid(), booking.Id, booking.UserId,
            booking.Status.ToApiCode(), booking.RejectReasonCode);
        await using var fake = await FakeGateway.Start();
        using var http = NotificationAdapter.CreateClient(fake.Address);

        var result = await new NotificationDelivery(new(http)).DeliverAsync(item, default);

        Assert.Equal(new DeliveryResult(DeliveryOutcome.Accepted, 1), result);
        var call = Assert.Single(fake.Calls);
        Assert.Equal(item.Id.ToString(), call.Key);
        using var json = JsonDocument.Parse(call.Body);
        Assert.Equal(booking.Id, json.RootElement.GetProperty("bookingId").GetGuid());
        Assert.Equal(booking.UserId, json.RootElement.GetProperty("userId").GetGuid());
        Assert.Equal("rejected", json.RootElement.GetProperty("status").GetString());
        Assert.Equal("overlap", json.RootElement.GetProperty("reason").GetString());
        Assert.Equal(1, fake.AcceptedCount);
    }

    [Theory]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    public async Task Temporary_failure_then_success_reuses_key_and_body(int status)
    {
        await using var fake = await FakeGateway.Start(new Reply(status), new Reply());
        using var http = NotificationAdapter.CreateClient(fake.Address);
        var result = await new NotificationDelivery(new(http)).DeliverAsync(Event(), default);

        Assert.Equal(new DeliveryResult(DeliveryOutcome.Accepted, 2), result);
        Assert.Equal(2, fake.Calls.Count);
        Assert.Single(fake.Calls.Distinct());
        Assert.Equal(1, fake.AcceptedCount);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(409)]
    [InlineData(429)]
    public async Task Client_error_is_terminal(int status)
    {
        await using var fake = await FakeGateway.Start(new Reply(status));
        using var http = NotificationAdapter.CreateClient(fake.Address);
        var result = await new NotificationDelivery(new(http)).DeliverAsync(Event(), default);

        Assert.Equal(new DeliveryResult(DeliveryOutcome.Rejected, 1), result);
        Assert.Single(fake.Calls);
        Assert.Equal(0, fake.AcceptedCount);
    }

    [Fact]
    public async Task Wrong_receipt_is_terminal_even_if_next_response_would_succeed()
    {
        const string other = """{"accepted":true,"notificationId":"22222222-2222-4222-8222-222222222222"}""";
        await using var fake = await FakeGateway.Start(new Reply(Body: other));
        using var http = NotificationAdapter.CreateClient(fake.Address);
        var result = await new NotificationDelivery(new(http)).DeliverAsync(Event(), default);

        Assert.Equal(new DeliveryResult(DeliveryOutcome.InvalidReceipt, 1), result);
        Assert.Single(fake.Calls);
    }

    [Fact]
    public async Task Attempts_are_capped_even_when_time_remains()
    {
        await using var fake = await FakeGateway.Start(new Reply(503), new Reply(503), new Reply(503));
        using var http = NotificationAdapter.CreateClient(fake.Address);
        var result = await new NotificationDelivery(new(http)).DeliverAsync(Event(), default);

        Assert.Equal(new DeliveryResult(DeliveryOutcome.Unavailable, 3), result);
        Assert.Equal(3, fake.Calls.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Lost_or_stalled_receipt_does_not_duplicate_mail(bool disconnect)
    {
        await using var fake = await FakeGateway.Start(new Reply(LoseReceipt: disconnect, StallBody: !disconnect));
        using var http = NotificationAdapter.CreateClient(fake.Address);
        var delivery = new NotificationDelivery(new(http)) { AttemptTimeout = TimeSpan.FromMilliseconds(500) };
        var result = await delivery.DeliverAsync(Event(), default).WaitAsync(TimeSpan.FromSeconds(4));

        Assert.Equal(new DeliveryResult(DeliveryOutcome.Accepted, 2), result);
        Assert.Equal(2, fake.Calls.Count);
        Assert.Single(fake.Calls.Distinct());
        Assert.Equal(1, fake.AcceptedCount);
    }

    [Fact]
    public async Task Overall_timeout_interrupts_body_read_before_attempt_timeout()
    {
        await using var fake = await FakeGateway.Start(new Reply(StallBody: true));
        using var http = NotificationAdapter.CreateClient(fake.Address);
        var delivery = new NotificationDelivery(new(http))
        {
            AttemptTimeout = TimeSpan.FromSeconds(10), TotalTimeout = TimeSpan.FromMilliseconds(600)
        };
        var clock = Stopwatch.StartNew();
        var result = await delivery.DeliverAsync(Event(), default).WaitAsync(TimeSpan.FromSeconds(4));

        Assert.Equal(new DeliveryResult(DeliveryOutcome.Timeout, 1), result);
        Assert.InRange(clock.ElapsedMilliseconds, 400, 3500);
        Assert.Single(fake.Calls);
    }

    [Fact]
    public async Task Retry_delay_is_part_of_total_budget()
    {
        await using var fake = await FakeGateway.Start(new Reply(503));
        using var http = NotificationAdapter.CreateClient(fake.Address);
        var delivery = new NotificationDelivery(new(http))
        {
            RetryDelay = TimeSpan.FromSeconds(10), TotalTimeout = TimeSpan.FromMilliseconds(600)
        };
        var result = await delivery.DeliverAsync(Event(), default).WaitAsync(TimeSpan.FromSeconds(4));

        Assert.Equal(new DeliveryResult(DeliveryOutcome.Timeout, 1), result);
        Assert.Single(fake.Calls);
    }

    [Fact]
    public async Task Caller_cancellation_is_not_a_retryable_timeout()
    {
        await using var fake = await FakeGateway.Start(new Reply(StallBody: true));
        using var http = NotificationAdapter.CreateClient(fake.Address);
        using var stop = new CancellationTokenSource();
        var delivery = new NotificationDelivery(new(http));
        var task = delivery.DeliverAsync(Event(), stop.Token);
        for (int i = 0; i < 100 && fake.Calls.IsEmpty; i++) await Task.Delay(10);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Single(fake.Calls);
    }
}
