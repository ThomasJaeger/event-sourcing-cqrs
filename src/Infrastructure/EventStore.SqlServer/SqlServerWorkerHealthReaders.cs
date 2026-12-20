using EventSourcingCqrs.Domain.Abstractions;

namespace EventSourcingCqrs.Infrastructure.EventStore.SqlServer;

public sealed class SqlServerDispatchHealthReader(ISqlServerConnectionFactory factory) : IDispatchHealthReader
{
    public async Task<DispatchHealth> ReadDispatchAsync(ConsumerProgress? checkpoint, CancellationToken ct)
    {
        await using var connection = await factory.OpenConnectionAsync(ct);
        await using var cmd = connection.CreateCommand();
        // Never READPAST a locked head. The worker also observes strict FIFO.
        cmd.CommandText = """
            SELECT p.global_position, p.enqueued_utc, p.attempt_count, p.next_attempt_at,
                   (SELECT MAX(sent_utc) FROM event_store.outbox WHERE sent_utc IS NOT NULL),
                   q.total
            FROM (SELECT COUNT_BIG(*) AS total FROM event_store.outbox_quarantine) q
            OUTER APPLY (
                SELECT TOP (1) global_position, enqueued_utc, attempt_count, next_attempt_at
                FROM event_store.outbox WHERE sent_utc IS NULL ORDER BY outbox_id
            ) p
            """;
        await using var row = await cmd.ExecuteReaderAsync(ct);
        await row.ReadAsync(ct);
        return new DispatchHealth("SQL Server outbox",
            row.IsDBNull(0) ? null : row.GetInt64(0),
            row.IsDBNull(1) ? null : row.GetDateTimeOffset(1),
            row.IsDBNull(4) ? null : row.GetDateTimeOffset(4),
            row.GetInt64(5),
            row.IsDBNull(2) ? null : row.GetInt32(2),
            row.IsDBNull(3) ? null : row.GetDateTimeOffset(3));
    }
}

public sealed class SqlServerScheduleHealthReader(ISqlServerConnectionFactory factory) : IScheduleHealthReader
{
    public async Task<ScheduleHealth> ReadScheduleAsync(CancellationToken ct)
    {
        await using var connection = await factory.OpenConnectionAsync(ct);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT_BIG(*), MIN(fire_at_utc), (SELECT COUNT_BIG(*) FROM event_store.delayed_commands_quarantine)
            FROM event_store.delayed_commands
            WHERE dispatched_at_utc IS NULL AND cancelled_at_utc IS NULL AND fire_at_utc <= SYSUTCDATETIME()
            """;
        await using var row = await cmd.ExecuteReaderAsync(ct);
        await row.ReadAsync(ct);
        return new ScheduleHealth(row.GetInt64(0), row.IsDBNull(1) ? null : row.GetDateTimeOffset(1), row.GetInt64(2));
    }
}
