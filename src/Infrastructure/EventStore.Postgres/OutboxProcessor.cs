using System.Text.Json;
using EventSourcingCqrs.Domain.Abstractions;
using EventSourcingCqrs.Infrastructure.Versioning;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace EventSourcingCqrs.Infrastructure.EventStore.Postgres;

// Pattern from Chapter 8: outbox processor drains pending events to the
// in-process bus, FIFO by outbox_id, with exponential-backoff retry and
// move-to-quarantine after MaxAttempts. Adapter-local per ADR 0004; the
// SQL Server adapter ships a parallel implementation in its own project.
//
// Each batch holds a transaction-scoped advisory lock shared by all processors.
// FOR UPDATE keeps rows pending until dispatch commits; no later position may
// overtake a retry or quarantined predecessor because projections use a global
// checkpoint. Crashes release both locks and leave the batch retryable.
//
// LISTEN/NOTIFY (migration 0005) wakes the processor on new outbox
// rows. The idle poll also runs if the listener drops or the trigger
// is disabled. See PostgresNotificationListener for both worker loops.
public sealed class OutboxProcessor : BackgroundService
{
    private readonly PostgresNotificationListener _listener;
    private readonly INpgsqlConnectionFactory _factory;
    private readonly IMessageDispatcher _dispatcher;
    private readonly EventTypeRegistry _registry;
    private readonly EventUpcasterPipeline _pipeline;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly OutboxRetryPolicy _retryPolicy;
    private readonly OutboxProcessorOptions _options;
    private readonly ILogger<OutboxProcessor> _logger;

    public OutboxProcessor(
        INpgsqlConnectionFactory factory,
        IMessageDispatcher dispatcher,
        EventTypeRegistry registry,
        JsonSerializerOptions jsonOptions,
        OutboxRetryPolicy retryPolicy,
        IOptions<OutboxProcessorOptions> options,
        ILogger<OutboxProcessor> logger,
        EventUpcasterPipeline pipeline)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(jsonOptions);
        ArgumentNullException.ThrowIfNull(retryPolicy);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(pipeline);
        _factory = factory;
        _dispatcher = dispatcher;
        _registry = registry;
        _jsonOptions = jsonOptions;
        _retryPolicy = retryPolicy;
        _options = options.Value;
        _logger = logger;
        _listener = new PostgresNotificationListener(factory, _options.NotificationChannelName,
            _options.IdlePollInterval, _options.TimeProvider, logger);
        _pipeline = pipeline;
    }

    public override async Task StartAsync(CancellationToken ct)
    {
        await base.StartAsync(ct);
        await _listener.Ready.WaitAsync(ct);
    }

    protected override Task ExecuteAsync(CancellationToken ct)
        => _listener.RunAsync(ProcessBatchAsync, ct);

    // Public so AdminConsole tooling and tests can drive a single batch
    // outside the background loop. The contract is "drain up to BatchSize
    // pending rows in one transaction; return the count processed."
    public async Task<int> ProcessBatchAsync(CancellationToken ct)
    {
        var nowOffset = _options.TimeProvider.GetUtcNow();
        var nowUtc = nowOffset.UtcDateTime;

        await using var connection = await _factory.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        // A global checkpoint requires one ordered delivery lane across workers.
        await using (var claim = connection.CreateCommand())
        {
            claim.Transaction = transaction;
            claim.CommandText = "SELECT pg_try_advisory_xact_lock(4995148773029072719)";
            if (!(bool)(await claim.ExecuteScalarAsync(ct))!)
                return 0;
        }

        var batch = await SelectPendingAsync(connection, transaction, nowUtc, ct);
        if (batch.Count == 0)
        {
            await transaction.CommitAsync(ct);
            return 0;
        }

        var processed = 0;
        foreach (var row in batch)
        {
            processed++;
            try
            {
                var message = HydrateMessage(row);
                await _dispatcher.DispatchAsync(message, ct);
                await MarkSentAsync(connection, transaction, row.OutboxId, nowUtc, ct);
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested)
                {
                    throw;
                }

                // Increment-then-check-then-quarantine ordering matches Chapter 8.
                // The UPDATE on a row about to die is a microscopic waste; splitting
                // the failure path in two to avoid it isn't worth the complexity.
                var newAttemptCount = row.AttemptCount + 1;
                var nextAttempt = _retryPolicy
                    .ComputeNextAttempt(newAttemptCount, nowOffset, _options.Jitter())
                    .UtcDateTime;
                await RecordFailureAsync(
                    connection, transaction, row.OutboxId,
                    newAttemptCount, ex.ToString(), nextAttempt, ct);

                if (newAttemptCount >= _options.MaxAttempts)
                {
                    await QuarantineAsync(connection, transaction, row.OutboxId, nowUtc, ct);
                    _logger.LogCritical(
                        "Outbox message quarantined after {MaxAttempts} attempts. " +
                        "OutboxId={OutboxId} EventId={EventId} EventType={EventType} " +
                        "LastError={LastError}",
                        _options.MaxAttempts, row.OutboxId, row.EventId, row.EventType, ex.Message);
                }
                else
                {
                    _logger.LogWarning(
                        "Outbox dispatch failed; will retry. " +
                        "OutboxId={OutboxId} EventId={EventId} EventType={EventType} " +
                        "AttemptCount={AttemptCount} NextAttemptAt={NextAttempt}",
                        row.OutboxId, row.EventId, row.EventType, newAttemptCount, nextAttempt);
                }
                // Do not advance any consumer beyond this failed event.
                break;
            }
        }

        await transaction.CommitAsync(ct);
        return processed;
    }

    private async Task<List<PendingOutboxRow>> SelectPendingAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        DateTime nowUtc,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText =
            "SELECT outbox_id, event_id, event_type, payload, metadata, attempt_count, " +
            "global_position, event_version " +
            "FROM event_store.outbox o " +
            "WHERE sent_utc IS NULL " +
            "  AND (next_attempt_at IS NULL OR next_attempt_at <= @now) " +
            "AND NOT EXISTS (SELECT 1 FROM event_store.outbox earlier " +
            "WHERE earlier.sent_utc IS NULL AND earlier.outbox_id < o.outbox_id " +
            "AND earlier.next_attempt_at > @now) " +
            // Quarantine is an operator-visible barrier, not permission to lose an event.
            "AND NOT EXISTS (SELECT 1 FROM event_store.outbox_quarantine q " +
            "WHERE q.outbox_id < o.outbox_id) " +
            "ORDER BY outbox_id " +
            "LIMIT @batch_size " +
            "FOR UPDATE";
        AddTimestampTz(cmd, "now", nowUtc);
        AddInteger(cmd, "batch_size", _options.BatchSize);

        var rows = new List<PendingOutboxRow>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            rows.Add(new PendingOutboxRow(
                OutboxId: reader.GetInt64(0),
                EventId: reader.GetGuid(1),
                EventType: reader.GetString(2),
                PayloadJson: reader.GetString(3),
                MetadataJson: reader.GetString(4),
                AttemptCount: reader.GetInt32(5),
                GlobalPosition: reader.GetInt64(6),
                EventVersion: reader.GetInt16(7)));
        }
        return rows;
    }

    private OutboxMessage HydrateMessage(PendingOutboxRow row)
    {
        var clrType = _pipeline.ResolveType(row.EventType, row.EventVersion);
        var payload = (IDomainEvent)JsonSerializer.Deserialize(
            row.PayloadJson, clrType, _jsonOptions)!;
        payload = _pipeline.Upcast(row.EventType, row.EventVersion, payload);
        var metadata = EventMetadataReader.Read(row.MetadataJson, _jsonOptions);
        return new OutboxMessage(
            OutboxId: row.OutboxId,
            EventId: row.EventId,
            EventType: row.EventType,
            EventVersion: _pipeline.CurrentVersionFor(row.EventType),
            Event: payload,
            Metadata: metadata,
            GlobalPosition: row.GlobalPosition,
            AttemptCount: row.AttemptCount);
    }

    private static async Task MarkSentAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long outboxId,
        DateTime nowUtc,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText =
            "UPDATE event_store.outbox SET sent_utc = @now WHERE outbox_id = @outbox_id";
        AddTimestampTz(cmd, "now", nowUtc);
        AddBigInt(cmd, "outbox_id", outboxId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task RecordFailureAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long outboxId,
        int attemptCount,
        string lastError,
        DateTime nextAttemptUtc,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText =
            "UPDATE event_store.outbox " +
            "SET attempt_count = @attempt_count, " +
            "    last_error = @last_error, " +
            "    next_attempt_at = @next_attempt_at " +
            "WHERE outbox_id = @outbox_id";
        AddInteger(cmd, "attempt_count", attemptCount);
        AddText(cmd, "last_error", lastError);
        AddTimestampTz(cmd, "next_attempt_at", nextAttemptUtc);
        AddBigInt(cmd, "outbox_id", outboxId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // Atomic CTE move. DELETE...RETURNING structurally carries attempt_count
    // and last_error out of the live outbox row rather than reading-then-
    // rebinding them in C#.
    //
    // outbox_quarantine carries pk_outbox_quarantine and nothing else: no unique
    // constraint on event_id, and no foreign key back to the live outbox, because
    // the live row is deleted on the move and an FK would block pruning. Nothing
    // re-queues a quarantined row today; a re-queue path is an operator tool this
    // repository has not built, and whatever builds it decides then whether a
    // second quarantine of the same event should collide or accumulate.
    private static async Task QuarantineAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long outboxId,
        DateTime nowUtc,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText =
            "WITH moved AS ( " +
            "  DELETE FROM event_store.outbox " +
            "  WHERE outbox_id = @outbox_id " +
            "  RETURNING outbox_id, event_id, event_type, event_version, payload, metadata, " +
            "            occurred_utc, attempt_count, last_error " +
            ") " +
            "INSERT INTO event_store.outbox_quarantine " +
            "  (outbox_id, event_id, event_type, event_version, payload, metadata, " +
            "   occurred_utc, attempt_count, final_error, quarantined_at) " +
            "SELECT outbox_id, event_id, event_type, event_version, payload, metadata, " +
            "       occurred_utc, attempt_count, last_error, @now " +
            "FROM moved";
        AddBigInt(cmd, "outbox_id", outboxId);
        AddTimestampTz(cmd, "now", nowUtc);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static void AddBigInt(NpgsqlCommand cmd, string name, long value)
        => cmd.Parameters.AddWithValue(name, NpgsqlDbType.Bigint, value);

    private static void AddInteger(NpgsqlCommand cmd, string name, int value)
        => cmd.Parameters.AddWithValue(name, NpgsqlDbType.Integer, value);

    private static void AddText(NpgsqlCommand cmd, string name, string value)
        => cmd.Parameters.AddWithValue(name, NpgsqlDbType.Text, value);

    private static void AddTimestampTz(NpgsqlCommand cmd, string name, DateTime utc)
    {
        if (utc.Kind != DateTimeKind.Utc)
        {
            throw new ArgumentException(
                $"Expected DateTimeKind.Utc on TIMESTAMPTZ parameter '{name}', got {utc.Kind}.",
                nameof(utc));
        }
        cmd.Parameters.AddWithValue(name, NpgsqlDbType.TimestampTz, utc);
    }

    private readonly record struct PendingOutboxRow(
        long OutboxId,
        Guid EventId,
        string EventType,
        string PayloadJson,
        string MetadataJson,
        int AttemptCount,
        long GlobalPosition,
        int EventVersion);
}
