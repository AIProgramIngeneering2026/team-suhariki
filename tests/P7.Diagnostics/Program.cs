using System.Net;
using System.Text.Json;
using ResourceBooking.Api.Notifications;
using ResourceBooking.Core.Bookings;
using ResourceBooking.Core.Dispatching;
using ResourceBooking.Core.Rules;
using ResourceBooking.Core.Storage;
using ResourceBooking.Notifications.Tests;

static void Require(bool ok, string error)
{
    if (!ok) throw new InvalidOperationException(error);
}

const string marker = "P7_PRIVATE_HEADER_BODY_82";
var repo = new InMemoryBookingRepository();
var resource = Guid.NewGuid();
var now = DateTimeOffset.UtcNow;
var dispatcher = new BookingCheckDispatcher(repo, new BookingRuleRegistry([new OverlapRule(), new UserLimitRule()]),
    new InMemoryBookingCheckReader(repo), new SystemClock());
var builder = WebApplication.CreateSlimBuilder();
RequestEvents.Configure(builder);
builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
await using var app = builder.Build();
app.Use(RequestEvents.Track);
app.UseRouting();
// Minimal test routes. tests/p7.py also exercises the production API and PostgreSQL.
var requests = new System.Collections.Concurrent.ConcurrentDictionary<Guid, Guid>();
app.MapPost("/api/bookings", async (HttpContext ctx) =>
{
    using var reader = new StreamReader(ctx.Request.Body);
    Require(await reader.ReadToEndAsync() == marker, "missing test document");
    var booking = Booking.Create(Guid.NewGuid(), Guid.NewGuid(), resource, now.AddHours(1), now.AddHours(2), now);
    await repo.AddAsync(booking);
    requests[booking.Id] = Guid.Parse(ctx.TraceIdentifier);
    ctx.Items["job_id"] = booking.Id;
    return Results.Accepted(value: booking.Id);
});
app.MapGet("/api/bookings/{bookingId}", async (Guid bookingId) =>
    (await repo.GetAsync(bookingId)).Status.ToApiCode());

await using var fake = await FakeGateway.Start(new Reply(503), new Reply(503), new Reply(503));
using var gateway = NotificationAdapter.CreateClient(fake.Address);
var delivery = new NotificationDelivery(new(gateway));
var output = Console.Out;
using var capture = new StringWriter();
Console.SetOut(TextWriter.Synchronized(capture));
try
{
    await app.StartAsync();
    using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
    client.DefaultRequestHeaders.Add("Authorization", "Bearer " + marker);
    client.DefaultRequestHeaders.Add("X-Request-Id", marker);
    foreach (var expected in new[] { "confirmed", "rejected" })
    {
        using var created = await client.PostAsync("/api/bookings?doc=" + marker, new StringContent(marker));
        Require(created.StatusCode == HttpStatusCode.Accepted, "POST");
        var id = await created.Content.ReadFromJsonAsync<Guid>();
        var correlation = requests[id];
        Require(created.Headers.GetValues("X-Request-Id").Single() == correlation.ToString(), "POST correlation");
        var batch = new JobEvents();
        await batch.Check(dispatcher, id, correlation, default);
        batch.Finish(true);
        var job = await repo.GetAsync(id);
        if (expected == "confirmed")
        {
            var item = new Notification(Guid.NewGuid(), id, job.UserId, expected, null, correlation);
            var result = await delivery.DeliverAsync(item, default);
            Require(fake.RequestIds.Count == 3 && fake.RequestIds.All(r => r == correlation.ToString()),
                "lost correlation during retry");
            JobEvents.Delivered(item, result);
            Require(result == new DeliveryResult(DeliveryOutcome.Unavailable, 3) &&
                fake.Calls.Count == 3 && fake.Calls.Distinct().Count() == 1, "retry budget or key");
        }
        else Require(job.RejectReasonCode == "interval_taken", "wrong reason");
        using var status = await client.GetAsync("/api/bookings/" + id);
        Require(await status.Content.ReadAsStringAsync() == expected, "GET status");
        var read = Guid.Parse(status.Headers.GetValues("X-Request-Id").Single());
        Require(read != correlation, "same request id");
        // Response bytes can reach HttpClient before middleware returns on another thread.
        for (var n = 0; n < 100 && !capture.ToString().Contains(read.ToString()); n++)
            await Task.Delay(10);
        var events = capture.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => JsonSerializer.Deserialize<JsonElement>(s)).Where(e => e.GetProperty("job_id").GetGuid() == id).ToList();
        void Check(string operation, string outcome, Guid request)
        {
            var e = events.Single(e => e.GetProperty("operation").GetString() == operation);
            Require(e.GetProperty("time").GetDateTimeOffset() >= now && e.GetProperty("level").GetString() != null &&
                e.GetProperty("correlation_id").GetGuid() == request && e.GetProperty("outcome").GetString() == outcome, operation);
        }
        Check("POST /api/bookings", "202", correlation);
        Check("booking.check.started", "started", correlation);
        Check("booking.check.finished", expected, correlation);
        Check("GET /api/bookings/{bookingId}", "200", read);
        if (expected == "confirmed") Check("notification.finished", "Unavailable", correlation);
    }
    await app.StopAsync();
    Require(!capture.ToString().Contains(marker), "secret in log");
}
finally { Console.SetOut(output); }
Console.Write(capture.ToString());
