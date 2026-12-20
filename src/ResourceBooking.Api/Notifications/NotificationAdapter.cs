using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace ResourceBooking.Api.Notifications;

public sealed record Notification(Guid Id, Guid BookingId, Guid UserId, string Status, string? Reason,
    Guid? CreationRequestId = null);

public enum DeliveryOutcome
{
    Accepted, Rejected, InvalidResponse, InvalidReceipt, Unavailable, Timeout
}

public sealed class NotificationAdapter(HttpClient http)
{
    public static HttpClient CreateClient(Uri address) =>
        new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        })
        {
            BaseAddress = address,
            Timeout = Timeout.InfiniteTimeSpan
        };

    public async Task<DeliveryOutcome> SendOnceAsync(Notification item, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/notifications");
        request.Headers.Add("Idempotency-Key", item.Id.ToString("D"));
        if (item.CreationRequestId is Guid correlation)
            request.Headers.Add("X-Request-Id", correlation.ToString());
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Content = JsonContent.Create(new { item.BookingId, item.UserId, item.Status, item.Reason });

        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable
                or HttpStatusCode.GatewayTimeout)
                return DeliveryOutcome.Unavailable;
            if ((int)response.StatusCode is >= 400 and < 500)
                return DeliveryOutcome.Rejected;
            if (response.StatusCode != HttpStatusCode.Accepted ||
                !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json",
                    StringComparison.OrdinalIgnoreCase) ||
                !response.Headers.TryGetValues("X-Request-Id", out var ids) ||
                ids.Count() != 1 || string.IsNullOrWhiteSpace(ids.First()))
                return DeliveryOutcome.InvalidResponse;

            // Limit the receipt even for a chunked response with no Content-Length.
            const int limit = 16 * 1024;
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var buffer = new byte[limit + 1];
            var count = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, ct);
            if (count > limit) return DeliveryOutcome.InvalidReceipt;
            using var json = JsonDocument.Parse(buffer.AsMemory(0, count));
            var receipt = json.RootElement;
            if (receipt.ValueKind != JsonValueKind.Object ||
                !receipt.TryGetProperty("accepted", out var accepted) || accepted.ValueKind != JsonValueKind.True ||
                !receipt.TryGetProperty("notificationId", out var id) || id.ValueKind != JsonValueKind.String ||
                !id.TryGetGuid(out var received) || received != item.Id)
                return DeliveryOutcome.InvalidReceipt;
            return DeliveryOutcome.Accepted;
        }
        catch (JsonException) { return DeliveryOutcome.InvalidReceipt; }
        catch (HttpRequestException) { return DeliveryOutcome.Unavailable; }
        catch (IOException) { return DeliveryOutcome.Unavailable; }
    }
}
