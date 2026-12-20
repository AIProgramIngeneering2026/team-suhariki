using System.Net;
using System.Security.Claims;
using System.Text.Json;
using ResourceBooking.Api.Notifications;
using ResourceBooking.Core.Bookings;
using ResourceBooking.Notifications.Tests;

static void Require(bool ok, string error)
{
    if (!ok) throw new InvalidOperationException(error);
}

const string secret = "P8_PRIVATE_DOCUMENT";
var one = Guid.NewGuid();
var two = Guid.NewGuid();
var store = new MemoryStore();
var agent = new ScriptedAgent();
var builder = WebApplication.CreateSlimBuilder();
RequestEvents.Configure(builder);
builder.Services.AddSingleton<IProposalTool>(agent);
builder.Services.AddSingleton<IProposalStore>(store);
builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
await using var app = builder.Build();
app.Use(RequestEvents.Track);
app.UseRouting();
app.Use(async (ctx, next) =>
{
    // Test-only identity. The Compose test also exercises production JWT validation.
    var actor = Guid.Parse(ctx.Request.Headers["Test-Actor"].ToString());
    var resource = actor == Guid.Empty ? Guid.NewGuid() : store.Resource;
    ctx.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
        { new Claim("sub", actor.ToString()), new Claim("managed_resource", resource.ToString()) }, "test"));
    try { await next(); }
    catch (ApiError e)
    {
        ctx.Response.StatusCode = e.Status;
        await ctx.Response.WriteAsJsonAsync(new { code = e.Code });
    }
});
ProposalApi.Map(app.MapGroup("/api"));
await app.StartAsync();
var handler = new LostReply();
using var client = new HttpClient(handler) { BaseAddress = new Uri(app.Urls.Single()) };
var ids = new HashSet<Guid>();

async Task<JsonElement> Send(Guid job, int expected = 200, string method = "POST",
    string suffix = "", object? body = null, Guid? actor = null)
{
    using var req = new HttpRequestMessage(new HttpMethod(method), $"/api/bookings/{job}/proposal{suffix}?q={secret}");
    req.Headers.Add("Test-Actor", (actor ?? one).ToString());
    req.Headers.Add("Authorization", "Bearer " + secret);
    if (body != null) req.Content = JsonContent.Create(body);
    using var res = await client.SendAsync(req);
    var id = Guid.Parse(res.Headers.GetValues("X-Request-Id").Single());
    lock (ids) Require(ids.Add(id), "correlation reused");
    Require((int)res.StatusCode == expected, $"expected {expected}, got {res.StatusCode}");
    return await res.Content.ReadFromJsonAsync<JsonElement>();
}

Task<JsonElement> Decide(Guid job, Guid proposal, string choice, string comment,
    int expected = 200, Guid? actor = null) =>
    Send(job, expected, suffix: $"/{proposal}/decision", body: new { choice, comment }, actor: actor);

static Guid ProposalKey(JsonElement p) => p.GetProperty("proposalId").GetGuid();

await using var gateway = await FakeGateway.Start();
using var http = NotificationAdapter.CreateClient(gateway.Address);
var delivery = new NotificationDelivery(new(http));
var rejected = store.Add();
await delivery.DeliverAsync(new Notification(Guid.NewGuid(), rejected, one, "rejected", "interval_taken"), default);
var before = gateway.Calls.Count;
Require(before == 1, "gateway baseline");
var stdout = Console.Out;
using var logs = new StringWriter();
Console.SetOut(TextWriter.Synchronized(logs));
try
{
    var inaccessible = store.Add();
    await Send(inaccessible, 404, actor: Guid.Empty);
    await Send(Guid.NewGuid(), 404);
    await Send(store.Add(BookingStatus.Requested), 409);
    await Send(store.Add(BookingStatus.Confirmed), 409);
    await Send(inaccessible, 404, "GET");
    await Decide(inaccessible, Guid.NewGuid(), "accepted", "test", 404);
    Require(agent.Calls == 0, "unauthorized or premature agent call");

    foreach (var (job, choice) in new[] { (store.Add(BookingStatus.Used), "accepted"), (rejected, "declined") })
    {
        var original = store.Jobs[job].Snapshot();
        var proposal = await Send(job);
        var key = ProposalKey(proposal);
        Require(proposal.GetProperty("status").GetString() == "pending" &&
            proposal.GetProperty("decision").ValueKind == JsonValueKind.Null &&
            proposal.GetProperty("advice").GetProperty("confidence").GetDouble() == 1 &&
            proposal.GetProperty("attempt").GetInt32() == original.CheckAttempt, "automatic decision");
        var calls = agent.Calls;
        Require((await Send(job)).GetRawText() == proposal.GetRawText(), "repeat analysis");
        await Decide(job, Guid.NewGuid(), choice, "test", 404);
        await Decide(job, key, choice, " ", 400);
        await Decide(job, key, "unknown", "test", 400);
        await Decide(job, key, choice, secret, 404, Guid.Empty);
        var result = await Decide(job, key, choice, secret);
        Require(result.GetProperty("status").GetString() == choice, "decision");
        await Decide(job, key, choice, "changed", 409);
        await Decide(job, key, choice == "accepted" ? "declined" : "accepted", secret, 409);
        Require((await Send(job, method: "GET", actor: two)).GetRawText() == result.GetRawText(), "next shift");
        Require(agent.Calls == calls && original == store.Jobs[job].Snapshot(), "side effects");
    }

    var parallel = store.Add();
    agent.Race = new Pair();
    var proposals = await Task.WhenAll(Send(parallel), Send(parallel, actor: two));
    agent.Race = null;
    Require(proposals[0].GetRawText() == proposals[1].GetRawText(), "duplicate proposal");

    var lost = store.Add();
    var lostId = ProposalKey(await Send(lost));
    handler.LoseNext = true;
    try { await Decide(lost, lostId, "accepted", secret); throw new Exception("response was delivered"); }
    catch (IOException e) when (e.Message == "lost reply") { }
    var retried = await Decide(lost, lostId, "accepted", secret);
    Require(retried.GetRawText() == handler.Discarded &&
        retried.GetProperty("decision").GetProperty("decidedAt").GetDateTimeOffset() != default, "lost reply retry");

    var race = store.Add();
    var candidate = ProposalKey(await Send(race));
    store.DecisionRace = new Pair();
    async Task<JsonElement> Vote(Guid actor, string choice)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/bookings/{race}/proposal/{candidate}/decision");
        req.Headers.Add("Test-Actor", actor.ToString());
        req.Content = JsonContent.Create(new { choice, comment = secret });
        using var response = await client.SendAsync(req);
        var row = await response.Content.ReadFromJsonAsync<JsonElement>();
        if (response.StatusCode == HttpStatusCode.OK)
            Require(row.GetProperty("status").GetString() == choice &&
                row.GetProperty("decision").GetProperty("operatorId").GetGuid() == actor, "wrong actor");
        else Require(response.StatusCode == HttpStatusCode.Conflict &&
            row.GetProperty("code").GetString() == "decision_conflict", "race conflict");
        return row;
    }
    var votes = await Task.WhenAll(Vote(one, "accepted"), Vote(two, "declined"));
    var winner = votes.Single(v => v.TryGetProperty("decision", out _));
    Require(winner.GetRawText() == (await Send(race, method: "GET")).GetRawText(), "lost winner");

    foreach (var fault in new[] { "timeout", "action", "evidence", "confidence", "injection", "status",
                                 "malformed", "reason", "empty", "negative", "string" })
    {
        var job = store.Add();
        var original = store.Jobs[job].Snapshot();
        agent.Fault = fault;
        await Send(job, fault == "timeout" ? 504 : 502);
        await Send(job, 404, "GET");
        await Decide(job, Guid.NewGuid(), "accepted", secret, 404);
        Require(!store.Saved.ContainsKey((job, 2)), "invalid proposal persisted");
        agent.Fault = null;
        Require((await Send(job)).GetProperty("status").GetString() == "pending", "retry " + fault);
        Require(original == store.Jobs[job].Snapshot(), "mutated Job");
    }
    Require(gateway.Calls.Count == before, "external calls");
    await app.StopAsync();
}
finally { Console.SetOut(stdout); }
var raw = logs.ToString();
Require(!raw.Contains(secret) && !raw.Contains(one.ToString()) && !raw.Contains(two.ToString()), "unsafe log");
var events = raw.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(s => JsonSerializer.Deserialize<JsonElement>(s)).ToList();
var pair = events.Where(e => e.GetProperty("job_id").GetGuid() == rejected &&
    e.GetProperty("outcome").GetString() == "200" && e.GetProperty("operation").GetString()!.StartsWith("POST")).ToList();
var analysis = pair.First();
var decision = pair.Single(e => e.GetProperty("operation").GetString()!.EndsWith("/decision"));
Require(decision.GetProperty("decision").GetString() == "declined" &&
    analysis.GetProperty("correlation_id").GetGuid() != decision.GetProperty("correlation_id").GetGuid() &&
    analysis.GetProperty("proposal_id").GetGuid() == decision.GetProperty("proposal_id").GetGuid(), "log linkage");
var failure = events.Single(e => e.GetProperty("reason").GetString() == "action");
foreach (var entry in new[] { analysis, decision, failure }) Console.WriteLine(entry.GetRawText());
Console.WriteLine($"PASS: gateway {before} -> {gateway.Calls.Count}, faults 11, proposals {store.Saved.Count}");
