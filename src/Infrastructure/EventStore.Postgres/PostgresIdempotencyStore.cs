using EventSourcingCqrs.Domain.Abstractions;
using NpgsqlTypes;

namespace EventSourcingCqrs.Infrastructure.EventStore.Postgres;

public sealed class PostgresIdempotencyStore : IIdempotencyStore
{
    private readonly INpgsqlConnectionFactory _factory;

    public PostgresIdempotencyStore(INpgsqlConnectionFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _factory = factory;
    }

    public async Task<CommandClaim> ClaimAsync(
        TenantId tenant, string idempotencyKey, string fingerprint, CancellationToken ct)
    {
        IdempotencyKeys.RequireValid(idempotencyKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);
        await using var connection = await _factory.OpenConnectionAsync(ct);
        await using var cmd = connection.CreateCommand();
        // The second statement gets a fresh READ COMMITTED snapshot after
        // waiting for the winning insert. A single CTE could miss that row.
        cmd.CommandText = """
            INSERT INTO event_store.command_intents (tenant_id, idempotency_key, request_fingerprint)
            SELECT @tenant, @key, CASE WHEN EXISTS (
                SELECT 1 FROM event_store.command_idempotency
                WHERE tenant_id = @tenant AND idempotency_key = @key)
                THEN NULL ELSE @fingerprint END
            ON CONFLICT (tenant_id, idempotency_key) DO NOTHING;

            SELECT i.request_fingerprint, c.tenant_id IS NOT NULL
            FROM event_store.command_intents i
            LEFT JOIN event_store.command_idempotency c
              ON c.tenant_id = i.tenant_id AND c.idempotency_key = i.idempotency_key
            WHERE i.tenant_id = @tenant AND i.idempotency_key = @key
            """;
        cmd.Parameters.AddWithValue("tenant", NpgsqlDbType.Uuid, tenant.Value);
        cmd.Parameters.AddWithValue("key", NpgsqlDbType.Text, idempotencyKey);
        cmd.Parameters.AddWithValue("fingerprint", NpgsqlDbType.Text, fingerprint);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            throw new InvalidOperationException("The command binding disappeared during dispatch.");
        return new CommandClaim(reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetBoolean(1));
    }

    public async Task<bool> ExistsAsync(TenantId tenant, string idempotencyKey, CancellationToken ct)
    {
        IdempotencyKeys.RequireValid(idempotencyKey);
        await using var connection = await _factory.OpenConnectionAsync(ct);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "SELECT 1 FROM event_store.command_idempotency " +
            "WHERE tenant_id = @tenant AND idempotency_key = @key";
        cmd.Parameters.AddWithValue("tenant", NpgsqlDbType.Uuid, tenant.Value);
        cmd.Parameters.AddWithValue("key", NpgsqlDbType.Text, idempotencyKey);
        var result = await cmd.ExecuteScalarAsync(ct);
        return result is not null and not DBNull;
    }

    public async Task<bool> TryRecordAsync(
        TenantId tenant, string idempotencyKey, string commandType, CancellationToken ct)
    {
        IdempotencyKeys.RequireValid(idempotencyKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(commandType);
        await using var connection = await _factory.OpenConnectionAsync(ct);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "INSERT INTO event_store.command_idempotency (tenant_id, idempotency_key, command_type) " +
            "VALUES (@tenant, @key, @command_type) " +
            "ON CONFLICT (tenant_id, idempotency_key) DO NOTHING";
        cmd.Parameters.AddWithValue("tenant", NpgsqlDbType.Uuid, tenant.Value);
        cmd.Parameters.AddWithValue("key", NpgsqlDbType.Text, idempotencyKey);
        cmd.Parameters.AddWithValue("command_type", NpgsqlDbType.Text, commandType);
        var rows = await cmd.ExecuteNonQueryAsync(ct);
        return rows == 1;
    }
}
