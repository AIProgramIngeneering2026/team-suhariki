using Microsoft.Extensions.Hosting;
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace ResourceBooking.Notifications.Tests;

internal record Reply(int Status = 202, string? Body = null, string? Type = "application/json; charset=utf-8",
    bool RequestId = true, bool StallBody = false, bool LoseReceipt = false);

internal sealed class FakeGateway : IAsyncDisposable
{
    readonly WebApplication app;
    readonly ConcurrentQueue<Reply> script;
    readonly ConcurrentDictionary<string, string> accepted = new();
    public ConcurrentQueue<(string Key, string Body)> Calls { get; } = new();
    public ConcurrentQueue<string> RequestIds { get; } = new();
    public int AcceptedCount => accepted.Count;
    public Uri Address => new(app.Urls.Single());

    FakeGateway(Reply[] replies)
    {
        script = new(replies);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        app = builder.Build();
        app.MapPost("/v1/notifications", Handle);
    }

    public static async Task<FakeGateway> Start(params Reply[] replies)
    {
        var fake = new FakeGateway(replies);
        await fake.app.StartAsync();
        return fake;
    }

    async Task Handle(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        var key = request.Headers["Idempotency-Key"].ToString();
        using var reader = new StreamReader(request.Body);
        var body = await reader.ReadToEndAsync(context.RequestAborted);
        RequestIds.Enqueue(request.Headers["X-Request-Id"].ToString());
        Calls.Enqueue((key, body));
        if (!Guid.TryParse(key, out _) || !request.HasJsonContentType())
        {
            response.StatusCode = 400;
            return;
        }

        // A lost acknowledgement must not cause another side effect.
        Reply reply;
        if (accepted.TryGetValue(key, out var previous))
            reply = new(previous == body ? 202 : 409);
        else
            reply = script.TryDequeue(out var next) ? next : new();

        if (reply.Status == 202 && accepted.GetOrAdd(key, body) != body)
            reply = new(409);
        if (reply.LoseReceipt)
        {
            context.Abort();
            return;
        }

        response.StatusCode = reply.Status;
        if (reply.Type != null) response.ContentType = reply.Type;
        if (reply.RequestId) response.Headers["X-Request-Id"] = Guid.NewGuid().ToString();
        if (reply.StallBody)
        {
            await response.StartAsync();
            await response.Body.FlushAsync(context.RequestAborted);
            await Task.Delay(Timeout.Infinite, context.RequestAborted);
        }
        await response.WriteAsync(reply.Body ?? JsonSerializer.Serialize(new
            { accepted = reply.Status == 202, notificationId = key }));
    }

    public async ValueTask DisposeAsync()
    {
        await app.StopAsync(TimeSpan.FromSeconds(2));
        await app.DisposeAsync();
    }
}
