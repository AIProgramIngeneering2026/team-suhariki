using System.Text.Json;

internal static class RequestEvents
{
    public static void Configure(WebApplicationBuilder builder) => builder.Logging.ClearProviders();

    public static void Write(string operation, string outcome, Guid? jobId = null,
        Guid? correlationId = null, string level = "info", int? attempts = null,
        Guid? proposalId = null, string? reason = null, string? decision = null)
    {
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            time = DateTimeOffset.UtcNow, level, operation, outcome,
            job_id = jobId, correlation_id = correlationId, attempts, proposal_id = proposalId, reason, decision
        }));
    }

    public static async Task Track(HttpContext context, RequestDelegate next)
    {
        var correlation = Guid.NewGuid();
        context.TraceIdentifier = correlation.ToString();
        context.Response.Headers["X-Request-Id"] = context.TraceIdentifier;
        var completed = false;
        try
        {
            await next(context);
            completed = true;
        }
        finally
        {
            // Only route templates from our application. Never log raw URLs, headers or bodies.
            var route = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "unmatched";
            var method = context.Request.Method switch { "GET" => "GET", "POST" => "POST", _ => "OTHER" };
            var status = completed ? context.Response.StatusCode : 500;
            var id = context.Items["job_id"] as Guid?;
            if (id == null && Guid.TryParse(context.Request.RouteValues["bookingId"] as string, out var booking))
                id = booking;
            Write($"{method} {route}", status.ToString(), id, correlation,
                status >= 500 ? "error" : status >= 400 ? "warning" : "info",
                proposalId: context.Items["proposal_id"] as Guid?, reason: context.Items["proposal_error"] as string,
                decision: context.Items["proposal_choice"] as string);
        }
    }
}
