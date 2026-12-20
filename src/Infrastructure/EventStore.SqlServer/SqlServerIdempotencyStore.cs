using System.Data;
using System.Text;
using EventSourcingCqrs.Domain.Abstractions;
using Microsoft.Data.SqlClient;

namespace EventSourcingCqrs.Infrastructure.EventStore.SqlServer;

public sealed class SqlServerIdempotencyStore : IIdempotencyStore
{
    private readonly ISqlServerConnectionFactory _factory;

    public SqlServerIdempotencyStore(ISqlServerConnectionFactory factory)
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
        // Lock only for the insert-if-absent statement. Release the key
        // range before the command enters the workflow and aggregate locks.
        await using var cmd = new SqlCommand("""
            INSERT INTO event_store.command_intents (tenant_id, idempotency_key_bytes, request_fingerprint)
            SELECT @tenant, @bytes, CASE WHEN EXISTS (
                SELECT 1 FROM event_store.command_idempotency
                WHERE tenant_id = @tenant AND idempotency_key_bytes = @bytes)
                THEN NULL ELSE @fingerprint END
            WHERE NOT EXISTS (
                SELECT 1 FROM event_store.command_intents WITH (UPDLOCK, HOLDLOCK)
                WHERE tenant_id = @tenant AND idempotency_key_bytes = @bytes);

            SELECT i.request_fingerprint, CAST(IIF(c.tenant_id IS NULL, 0, 1) AS bit)
            FROM event_store.command_intents i
            LEFT JOIN event_store.command_idempotency c
              ON c.tenant_id = i.tenant_id AND c.idempotency_key_bytes = i.idempotency_key_bytes
            WHERE i.tenant_id = @tenant AND i.idempotency_key_bytes = @bytes
            """, connection);
        AddUuid(cmd, "tenant", tenant.Value);
        AddKeyBytes(cmd, idempotencyKey);
        cmd.Parameters.Add("@fingerprint", SqlDbType.VarChar, -1).Value = fingerprint;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            throw new InvalidOperationException("The command binding disappeared during dispatch.");
        return new CommandClaim(reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetBoolean(1));
    }

    public async Task<bool> ExistsAsync(TenantId tenant, string idempotencyKey, CancellationToken ct)
    {
        IdempotencyKeys.RequireValid(idempotencyKey);

        await using var connection = await _factory.OpenConnectionAsync(ct);
        await using var cmd = new SqlCommand(
            "SELECT 1 FROM event_store.command_idempotency " +
            "WHERE tenant_id = @tenant AND idempotency_key_bytes = @bytes",
            connection);
        AddUuid(cmd, "tenant", tenant.Value);
        AddKeyBytes(cmd, idempotencyKey);

        var result = await cmd.ExecuteScalarAsync(ct);
        return result is not null and not DBNull;
    }

    // The counterpart of PostgreSQL's INSERT ... ON CONFLICT DO NOTHING, and the reason this class
    // exists rather than a shared one.
    //
    // T-SQL has no ON CONFLICT. The obvious translations are all wrong in a way that only shows up
    // under load:
    //
    //   IF NOT EXISTS (...) INSERT ...   is check-then-act. Two dispatches of the same key can
    //                                    both pass the check, and the second insert raises 2627.
    //   INSERT, catch 2627               works, but makes an expected race an exception, which the
    //                                    PostgreSQL side deliberately avoids.
    //   MERGE                            is not concurrency-safe here without the same hints below.
    //
    // INSERT ... SELECT ... WHERE NOT EXISTS with UPDLOCK and HOLDLOCK is the idiom that is atomic.
    // HOLDLOCK takes a range lock on the key even when no row exists, so a second transaction
    // testing the same key blocks until the first commits and then sees the row. The engine decides
    // the race, not the application, and the loser learns it lost from a rows-affected count of
    // zero rather than from an exception. Same observable contract as the PostgreSQL store: true on
    // a first write, false on a race-loss, no throw either way.
    public async Task<bool> TryRecordAsync(
        TenantId tenant, string idempotencyKey, string commandType, CancellationToken ct)
    {
        IdempotencyKeys.RequireValid(idempotencyKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(commandType);

        await using var connection = await _factory.OpenConnectionAsync(ct);
        await using var cmd = new SqlCommand(
            "INSERT INTO event_store.command_idempotency (tenant_id, idempotency_key, command_type) " +
            "SELECT @tenant, @key, @command_type " +
            "WHERE NOT EXISTS ( " +
            "    SELECT 1 FROM event_store.command_idempotency WITH (UPDLOCK, HOLDLOCK) " +
            "    WHERE tenant_id = @tenant AND idempotency_key_bytes = @bytes)",
            connection);
        AddUuid(cmd, "tenant", tenant.Value);
        AddKeyBytes(cmd, idempotencyKey);
        // NVARCHAR arrives losslessly even when the connection code page
        // differs from the UTF-8 column. SQL Server performs the conversion.
        cmd.Parameters.Add("@key", SqlDbType.NVarChar, IdempotencyKeys.MaximumBytes).Value = idempotencyKey;
        cmd.Parameters.Add("@command_type", SqlDbType.NVarChar, -1).Value = commandType;

        var rows = await cmd.ExecuteNonQueryAsync(ct);
        return rows == 1;
    }

    private static void AddUuid(SqlCommand cmd, string name, Guid value)
        => cmd.Parameters.Add("@" + name, SqlDbType.UniqueIdentifier).Value = value;

    private static void AddKeyBytes(SqlCommand cmd, string key)
        => cmd.Parameters.Add("@bytes", SqlDbType.VarBinary, IdempotencyKeys.MaximumBytes).Value =
            Encoding.UTF8.GetBytes(key);
}
