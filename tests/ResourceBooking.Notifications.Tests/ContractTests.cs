using ResourceBooking.Api.Notifications;

namespace ResourceBooking.Notifications.Tests;

public class ContractTests
{
    static readonly Notification Item = new(Guid.Parse("11111111-1111-4111-8111-111111111111"),
        Guid.NewGuid(), Guid.NewGuid(), "confirmed", null);
    const string Valid = """{"accepted":true,"notificationId":"11111111-1111-4111-8111-111111111111"}""";

    static async Task<DeliveryOutcome> Send(Reply reply)
    {
        await using var fake = await FakeGateway.Start(reply);
        using var http = NotificationAdapter.CreateClient(fake.Address);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = await new NotificationAdapter(http).SendOnceAsync(Item, guard.Token);
        Assert.Single(fake.Calls);
        return result;
    }

    [Theory]
    [InlineData(200, "application/json", true)]
    [InlineData(202, "text/plain", true)]
    [InlineData(202, null, true)]
    [InlineData(202, "application/json", false)]
    [InlineData(302, "application/json", true)]
    public async Task Readable_receipt_does_not_override_http_contract(int status, string? type, bool requestId)
    {
        Assert.Equal(DeliveryOutcome.InvalidResponse, await Send(new(status, Valid, type, requestId)));
    }

    [Fact]
    public async Task Valid_receipt_with_charset_is_accepted()
    {
        Assert.Equal(DeliveryOutcome.Accepted, await Send(new(Body: Valid)));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"accepted":false,"notificationId":"11111111-1111-4111-8111-111111111111"}""")]
    [InlineData("""{"accepted":true,"notificationId":42}""")]
    [InlineData("""{"accepted":true,"notificationId":"bad"}""")]
    public async Task Invalid_receipt_is_not_success(string body)
    {
        Assert.Equal(DeliveryOutcome.InvalidReceipt, await Send(new(Body: body)));
    }

    [Fact]
    public async Task Receipt_for_another_notification_is_rejected()
    {
        const string other = """{"accepted":true,"notificationId":"22222222-2222-4222-8222-222222222222"}""";
        Assert.Equal(DeliveryOutcome.InvalidReceipt, await Send(new(Body: other)));
    }
}
