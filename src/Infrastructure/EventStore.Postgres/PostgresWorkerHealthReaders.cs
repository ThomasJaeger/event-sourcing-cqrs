using EventSourcingCqrs.Domain.Abstractions;

namespace EventSourcingCqrs.Infrastructure.EventStore.Postgres;

public sealed class PostgresDispatchHealthReader(INpgsqlConnectionFactory factory) : IDispatchHealthReader
{
    public async Task<DispatchHealth> ReadDispatchAsync(ConsumerProgress? checkpoint, CancellationToken ct)
    {
        await using var connection = await factory.OpenConnectionAsync(ct);
        await using var cmd = connection.CreateCommand();
        // The oldest unsent row remains the barrier during backoff. A due-only
        // query would hide it and report a later tenant's work as the head.
        cmd.CommandText = """
            SELECT p.global_position, p.enqueued_utc, p.attempt_count, p.next_attempt_at,
                   (SELECT max(sent_utc) FROM event_store.outbox WHERE sent_utc IS NOT NULL),
                   q.total
            FROM (SELECT count(*) AS total FROM event_store.outbox_quarantine) q
            LEFT JOIN (
                SELECT global_position, enqueued_utc, attempt_count, next_attempt_at
                FROM event_store.outbox WHERE sent_utc IS NULL ORDER BY outbox_id LIMIT 1
            ) p ON true
            """;
        await using var row = await cmd.ExecuteReaderAsync(ct);
        await row.ReadAsync(ct);
        return new DispatchHealth("PostgreSQL outbox",
            row.IsDBNull(0) ? null : row.GetInt64(0),
            row.IsDBNull(1) ? null : row.GetDateTime(1),
            row.IsDBNull(4) ? null : row.GetDateTime(4),
            row.GetInt64(5),
            row.IsDBNull(2) ? null : row.GetInt32(2),
            row.IsDBNull(3) ? null : row.GetDateTime(3));
    }
}

public sealed class PostgresScheduleHealthReader(INpgsqlConnectionFactory factory) : IScheduleHealthReader
{
    public async Task<ScheduleHealth> ReadScheduleAsync(CancellationToken ct)
    {
        await using var connection = await factory.OpenConnectionAsync(ct);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT count(*), min(fire_at_utc), (SELECT count(*) FROM event_store.delayed_commands_quarantine)
            FROM event_store.delayed_commands
            WHERE dispatched_at_utc IS NULL AND cancelled_at_utc IS NULL AND fire_at_utc <= now()
            """;
        await using var row = await cmd.ExecuteReaderAsync(ct);
        await row.ReadAsync(ct);
        return new ScheduleHealth(row.GetInt64(0), row.IsDBNull(1) ? null : row.GetDateTime(1), row.GetInt64(2));
    }
}
