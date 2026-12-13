using System.Net;
using System.Net.Http.Json;

namespace ResourceBooking.Notifications.Tests;

public class FakeGatewayTests
{
    [Fact]
    public async Task Same_key_replays_receipt_and_rejects_changed_payload()
    {
        await using var fake = await FakeGateway.Start();
        using var client = new HttpClient { BaseAddress = fake.Address };
        client.DefaultRequestHeaders.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var bookingId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        Task<HttpResponseMessage> Send(string status) =>
            client.PostAsJsonAsync("/v1/notifications", new { bookingId, userId, status, reason = (string?)null });

        using var first = await Send("confirmed");
        using var replay = await Send("confirmed");
        using var conflict = await Send("cancelled");
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal(first.StatusCode, replay.StatusCode);
        Assert.Equal(await first.Content.ReadAsStringAsync(), await replay.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal(1, fake.AcceptedCount);
    }
}
