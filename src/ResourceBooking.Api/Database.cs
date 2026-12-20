using Npgsql;
using ResourceBooking.Core.Bookings;
using ResourceBooking.Core.Dispatching;
using ResourceBooking.Core.Storage;
using System.Text.Json;

sealed class Database(NpgsqlDataSource source)
{
    // Small prototype: serialize transactions, including rule reads and the final transition.
    public async Task<T> Run<T>(Func<Session,Task<T>> operation, CancellationToken ct = default)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var session = new Session(connection);
        await session.Execute("select pg_advisory_xact_lock(4032026)");
        var result = await operation(session);
        await transaction.CommitAsync(ct);
        return result;
    }

    public Task Migrate() => Run(async s =>
    {
        var assembly = typeof(Database).Assembly;
        foreach (var migration in assembly.GetManifestResourceNames().Where(n => n.EndsWith(".sql")).Order())
        {
            if (await s.Scalar("select to_regclass('schema_versions')::text") is string &&
                await s.Scalar("select version from schema_versions where version=$1", migration) is string)
                continue;
            using var file = new StreamReader(assembly.GetManifestResourceStream(migration)!);
            await s.Execute(await file.ReadToEndAsync());
            await s.Execute("insert into schema_versions values ($1)", migration);
        }
        return true;
    });
}

sealed class Session(NpgsqlConnection connection) : IBookingRepository, IClock
{
    NpgsqlCommand Command(string sql, params object[] values)
    {
        var cmd = new NpgsqlCommand(sql, connection);
        foreach (var value in values) cmd.Parameters.Add(new NpgsqlParameter { Value = value });
        return cmd;
    }

    public DateTimeOffset UtcNow
    {
        get { using var cmd = Command("select clock_timestamp()"); return (DateTime)cmd.ExecuteScalar()!; }
    }

    public async Task<object?> Scalar(string sql, params object[] values)
    {
        await using var cmd = Command(sql, values);
        return await cmd.ExecuteScalarAsync();
    }

    public async Task Execute(string sql, params object[] values)
    {
        await using var cmd = Command(sql, values);
        await cmd.ExecuteNonQueryAsync();
    }

    static Booking Decode(string json) => Booking.Restore(JsonSerializer.Deserialize<BookingSnapshot>(json)!);
    public Task AddAsync(Booking b, CancellationToken ct = default) => AddWithRequestAsync(b, null);

    public async Task<Guid?> CreationRequest(Guid id) =>
        await Scalar("select creation_request_id from bookings where id=$1", id) as Guid?;

    public async Task AddWithRequestAsync(Booking b, Guid? requestId)
    {
        await Execute("insert into bookings(id,snapshot,creation_request_id) values ($1,$2::jsonb,$3)",
            b.Id, JsonSerializer.Serialize(b.Snapshot()), (object?)requestId ?? DBNull.Value);
        await History(b);
    }

    async Task History(Booking b)
    {
        var status = b.Status.ToApiCode();
        await Execute("insert into booking_history(booking_id,status) values ($1,$2)", b.Id, status);
        if (b.Status is BookingStatus.Confirmed or BookingStatus.Rejected
            or BookingStatus.Cancelled or BookingStatus.Expired)
        {
            // The same transaction saves the booking, its history and the event payload.
            await Execute("""
                insert into notification_outbox(booking_id,user_id,event,reason)
                values ($1,$2,$3,nullif($4,''))
                """, b.Id, b.UserId, status, b.RejectReasonCode ?? "");
        }
    }

    public async Task<Booking> GetAsync(Guid id, CancellationToken ct = default) =>
        await Scalar("select snapshot::text from bookings where id=$1", id) is string json
            ? Decode(json) : throw new BookingNotFoundException(id);

    public async Task<T> UpdateAsync<T>(Guid id, Func<Booking,T> change, CancellationToken ct = default)
    {
        var b = await GetAsync(id, ct);
        var previous = b.Snapshot();
        var result = change(b);
        if (previous != b.Snapshot())
            await Execute("update bookings set snapshot=$2::jsonb,updated_at=clock_timestamp() where id=$1", id, JsonSerializer.Serialize(b.Snapshot()));
        if (previous.Status != b.Status) await History(b);
        return result;
    }

    public async Task<IReadOnlyList<Booking>> FindAsync(Func<Booking,bool> predicate, CancellationToken ct = default)
    {
        using var cmd = Command("select snapshot::text from bookings order by created_at,id");
        await using var rows = await cmd.ExecuteReaderAsync(ct);
        var result = new List<Booking>();
        while (await rows.ReadAsync(ct))
        {
            var b = Decode(rows.GetString(0));
            if (predicate(b)) result.Add(b);
        }
        return result;
    }
}
