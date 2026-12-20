using System.Data.Common;
using EventSourcingCqrs.Domain.Abstractions;
using Npgsql;
using NpgsqlTypes;

namespace EventSourcingCqrs.Infrastructure.ReadModels.Postgres;

// PostgreSQL implementation of ICheckpointStore. A projection's checkpoint is
// one row in read_models.projection_checkpoints keyed by projection name.
//
// AdvanceAsync runs inside the caller's transaction so the checkpoint moves
// atomically with the read-model write the handler just made. The UPSERT only
// writes on forward progress: an at-least-once redelivery carrying
// an already-processed position leaves the stored position untouched.
public sealed class PostgresCheckpointStore : ICheckpointStore, IConsumerProgressReader
{
    private readonly IReadModelConnectionFactory _factory;

    public PostgresCheckpointStore(IReadModelConnectionFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _factory = factory;
    }

    public async Task<long> GetPositionAsync(string projectionName, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectionName);

        await using var connection = await _factory.OpenConnectionAsync(ct);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "SELECT position FROM read_models.projection_checkpoints " +
            "WHERE projection_name = @projection_name";
        cmd.Parameters.AddWithValue("projection_name", NpgsqlDbType.Text, projectionName);

        // No row: the projection has never checkpointed. 0 is the "from the
        // start" position; ReadAllAsync treats it as an exclusive lower bound,
        // so the first event read is global_position 1.
        var result = await cmd.ExecuteScalarAsync(ct);
        return result is null or DBNull ? 0L : (long)result;
    }

    public async Task<long> GetPositionAsync(
        string projectionName,
        DbTransaction transaction,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectionName);
        ArgumentNullException.ThrowIfNull(transaction);

        // Same SELECT as the non-transactional overload, joined to the caller's
        // transaction so the read sees the handler's own uncommitted advance
        // (read-your-own-writes) and runs at the transaction's isolation level.
        var npgsqlTransaction = (NpgsqlTransaction)transaction;
        await using var cmd = npgsqlTransaction.Connection!.CreateCommand();
        cmd.Transaction = npgsqlTransaction;
        // Establish and lock the checkpoint even on the first delivery. The lock is held
        // through the read-model mutation and checkpoint commit, so two consumers cannot
        // both apply the same event after reading the same old position.
        cmd.CommandText =
            "INSERT INTO read_models.projection_checkpoints (projection_name, position) " +
            "VALUES (@projection_name, 0) ON CONFLICT DO NOTHING; " +
            "SELECT position FROM read_models.projection_checkpoints " +
            "WHERE projection_name = @projection_name FOR UPDATE";
        cmd.Parameters.AddWithValue("projection_name", NpgsqlDbType.Text, projectionName);

        var result = await cmd.ExecuteScalarAsync(ct);
        return result is null or DBNull ? 0L : (long)result;
    }

    public async Task AdvanceAsync(
        string projectionName,
        long position,
        DbTransaction transaction,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectionName);
        ArgumentNullException.ThrowIfNull(transaction);

        // The caller owns the transaction; the checkpoint advance joins it so
        // it commits or rolls back with the read-model write. A non-Npgsql
        // transaction here is a wiring bug, and the cast surfaces it loudly.
        var npgsqlTransaction = (NpgsqlTransaction)transaction;
        await using var cmd = npgsqlTransaction.Connection!.CreateCommand();
        cmd.Transaction = npgsqlTransaction;
        await AdvanceAsync(cmd, projectionName, position, delivered: true, ct);
    }

    public Task AdvanceAsync(string projectionName, long position, CancellationToken ct)
        => AdvanceStandaloneAsync(projectionName, position, delivered: true, ct);

    public Task AdvanceFilteredAsync(string name, long position, CancellationToken ct)
        => AdvanceStandaloneAsync(name, position, delivered: false, ct);

    private async Task AdvanceStandaloneAsync(string name, long position, bool delivered, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        await using var connection = await _factory.OpenConnectionAsync(ct);
        await using var cmd = connection.CreateCommand();
        await AdvanceAsync(cmd, name, position, delivered, ct);
    }

    private static async Task AdvanceAsync(NpgsqlCommand cmd, string name, long position, bool delivered,
        CancellationToken ct)
    {
        cmd.CommandText = """
            INSERT INTO read_models.projection_checkpoints AS pc
                (projection_name, position, last_success_utc)
            VALUES (@name, @position, CASE WHEN @delivered AND @position > 0 THEN clock_timestamp() END)
            ON CONFLICT (projection_name) DO UPDATE
                SET position = EXCLUDED.position,
                    last_success_utc = COALESCE(EXCLUDED.last_success_utc, pc.last_success_utc)
            WHERE EXCLUDED.position > pc.position
            """;
        cmd.Parameters.AddWithValue("name", NpgsqlDbType.Text, name);
        cmd.Parameters.AddWithValue("position", NpgsqlDbType.Bigint, position);
        cmd.Parameters.AddWithValue("delivered", NpgsqlDbType.Boolean, delivered);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<ConsumerProgress>> ReadProgressAsync(CancellationToken ct)
    {
        await using var connection = await _factory.OpenConnectionAsync(ct);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT projection_name, position, last_success_utc
            FROM read_models.projection_checkpoints ORDER BY projection_name
            """;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<ConsumerProgress>();
        while (await reader.ReadAsync(ct))
            rows.Add(new ConsumerProgress(reader.GetString(0), reader.GetInt64(1),
                reader.IsDBNull(2) ? null : reader.GetDateTime(2)));
        return rows;
    }
}
