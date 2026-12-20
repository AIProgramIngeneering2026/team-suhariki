using ResourceBooking.Api.Notifications;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using ResourceBooking.Core.Bookings;
using ResourceBooking.Core.Errors;
using ResourceBooking.Core.Rules;
using ResourceBooking.Core.Storage;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);
// Framework request logs can include query strings. Only emit our allowlisted events.
RequestEvents.Configure(builder);
var secret = builder.Configuration["JWT_SECRET"] ?? throw new InvalidOperationException("Требуется JWT_SECRET");
if (Encoding.UTF8.GetByteCount(secret) < 32) throw new InvalidOperationException("JWT_SECRET короче 32 байт");
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
{
    o.MapInboundClaims = false;
    o.TokenValidationParameters = new()
    {
        ValidIssuer = "resource-booking", ValidAudience = "resource-booking-api",
        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret)),
        ValidateIssuerSigningKey = true, ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
        ClockSkew = TimeSpan.Zero
    };
});
builder.Services.AddRateLimiter(o =>
{
    o.AddPolicy("user", ctx => RateLimitPartition.GetSlidingWindowLimiter(ctx.User.FindFirst("sub")!.Value,
        _ => new SlidingWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1), SegmentsPerWindow = 60 }));
    o.OnRejected = (_,_) => throw new ApiError(429,"rate_limited","Слишком много запросов");
});
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(builder.Configuration.GetConnectionString("Bookings")
    ?? throw new InvalidOperationException("Требуется строка подключения Bookings")));
builder.Services.AddSingleton<Database>();
builder.Services.AddHostedService<Worker>();
var gateway = builder.Configuration["NOTIFICATION_BASE_URL"];
if (!string.IsNullOrWhiteSpace(gateway))
{
    if (!Uri.TryCreate(gateway, UriKind.Absolute, out var address) ||
        address.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(address.UserInfo) ||
        address.PathAndQuery != "/" || !string.IsNullOrEmpty(address.Fragment))
        throw new InvalidOperationException("NOTIFICATION_BASE_URL должен содержать только адрес HTTP(S) шлюза");
    builder.Services.AddSingleton(_ => NotificationAdapter.CreateClient(address));
    builder.Services.AddSingleton<NotificationAdapter>();
    builder.Services.AddSingleton<NotificationDelivery>();
    builder.Services.AddHostedService<NotificationWorker>();
}
var app = builder.Build();
await app.Services.GetRequiredService<Database>().Migrate();
app.Use(RequestEvents.Track);
app.UseRouting();
app.Use(async (ctx,next) =>
{
    try
    {
        await next();
        if (ctx.Response.StatusCode is 404 or 405 && !ctx.Response.HasStarted)
            throw ctx.Response.StatusCode == 404 ? new ApiError(404,"route_not_found","Маршрут не найден")
                : new ApiError(405,"method_not_allowed","Метод не поддерживается");
    }
    catch (Exception e) when (!ctx.Response.HasStarted)
    {
        var err = e switch
        {
            ApiError a => a,
            BookingNotFoundException => ApiError.Missing(),
            InvalidTransitionException t => new ApiError(409,t.Code,"Переход недоступен",null,new { currentStatus=t.From.ToApiCode() }),
            InvalidParamsException p => new ApiError(400,p.Field switch { "end"=>"invalid_interval","start"=>"interval_started",_=>p.Code },p.Message,p.Field),
            UnknownOperationException u => new ApiError(400,u.Code,u.Message),
            JsonException => ApiError.Invalid("body"),
            NpgsqlException => new ApiError(503,"service_unavailable","Хранилище недоступно"),
            _ => new ApiError(500,"internal_error","Внутренняя ошибка сервиса")
        };
        ctx.Response.StatusCode = err.Status;
        if(err.Code is "rate_limited" or "service_unavailable") ctx.Response.Headers.RetryAfter = "60";
        await ctx.Response.WriteAsJsonAsync(new { error = new { code=err.Code,message=err.Message,field=err.Field,details=err.Details,requestId=ctx.TraceIdentifier } });
    }
});
app.UseAuthentication();
app.Use(async (ctx,next) =>
{
    if(ctx.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>() != null &&
        (!Guid.TryParse(ctx.User.FindFirst("sub")?.Value,out var id) || id==Guid.Empty))
        throw new ApiError(401,"unauthenticated","Требуется действительный токен");
    await next();
});
app.UseRateLimiter();
app.MapGet("/health/live", () => Results.Ok(new { status = "ok" }));
app.MapGet("/health/ready", Readiness);
app.MapGet("/health", Readiness);
var api = app.MapGroup("/api").RequireRateLimiting("user");
api.MapPost("/bookings", BookingApi.Create);
api.MapGet("/bookings/{bookingId}", BookingApi.Get);
api.MapPost("/bookings/{bookingId}/cancel", (HttpContext c,Database d,string bookingId)=>BookingApi.Change(c,d,bookingId,false));
api.MapPost("/bookings/{bookingId}/check-in", (HttpContext c,Database d,string bookingId)=>BookingApi.Change(c,d,bookingId,true));
api.MapGet("/bookings", BookingApi.List);
api.MapGet("/resources", BookingApi.Search);
api.MapGet("/managed-resources/{resourceId}/bookings", BookingApi.Managed);
app.Run();

static async Task<IResult> Readiness(NpgsqlDataSource source, CancellationToken ct)
{
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
    deadline.CancelAfter(TimeSpan.FromSeconds(2));
    try
    {
        await using var command = source.CreateCommand("select 1 from bookings limit 0");
        command.CommandTimeout = 2;
        await command.ExecuteNonQueryAsync(deadline.Token);
        return Results.Ok(new { status = "ok", checks = new { database = "ok" } });
    }
    catch (Exception e) when (e is NpgsqlException or SocketException or TimeoutException or OperationCanceledException)
    {
        return Results.Json(new { status = "degraded", checks = new { database = "unavailable" } }, statusCode: 503);
    }
}

sealed class ApiError(int status,string code,string message,string? field=null,object? details=null) : Exception(message)
{
    public int Status => status;
    public string Code => code;
    public string? Field => field;
    public object? Details => details;
    public static ApiError Missing() => new(404,"booking_not_found","Бронь не найдена");
    public static ApiError Invalid(string field,string problem="wrong_format") => new(400,"invalid_params","Проверьте поле " + field,
        field,new { violations=new[] { new { field,problem } } });
}

