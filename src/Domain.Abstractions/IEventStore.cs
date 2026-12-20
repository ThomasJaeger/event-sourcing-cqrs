namespace EventSourcingCqrs.Domain.Abstractions;

public interface IEventStore
{
    // A receipt is part of the event append, never a separately committed cache.
    // Engines may optimize this metadata lookup without hydrating event payloads.
    async Task<bool> HasCommittedCommandAsync(StreamId streamId, string key, CancellationToken ct)
        => await ReadCommandReceiptAsync(streamId, key, ct) is not null;

    async Task<EventMetadata?> ReadCommandReceiptAsync(StreamId streamId, string key, CancellationToken ct)
        => (await ReadStreamAsync(streamId, 0, ct))
            .FirstOrDefault(e => e.Metadata.IdempotencyKey == key)?.Metadata;

    // Both append paths take a single stream and contiguous versions starting at
    // expectedVersion + 1. Metadata must match the stream tenant and envelope id.
    // Require a nonempty id, a payload and a schema version in 1..32767.
    // A malformed request throws ArgumentException. A valid nonempty batch
    // whose expectedVersion differs from the stream head (zero for an empty
    // stream) throws ConcurrencyException. Neither failure writes a prefix.
    Task AppendAsync(
        StreamId streamId,
        int expectedVersion,
        IReadOnlyList<EventEnvelope> events,
        CancellationToken ct);

    Task<IReadOnlyList<EventEnvelope>> ReadStreamAsync(
        StreamId streamId,
        int fromVersion = 0,
        CancellationToken ct = default);

    // Appends process-manager events to the shared events table, skipping the
    // outbox (ADR 0013): PM events are internal coordination state, not an
    // integration contract, so they are never published to subscribers.
    // Optimistic concurrency uses the same (stream_id, stream_version)
    // constraint as AppendAsync and throws ConcurrencyException on conflict.
    Task AppendProcessManagerEventsAsync(
        StreamId streamId,
        int expectedVersion,
        IReadOnlyList<ProcessManagerEventEnvelope> events,
        CancellationToken ct);

    // Reads a process-manager stream for rehydration. Resolves payload types
    // through the PM type registry and requires a pm- prefixed StreamId,
    // failing loudly otherwise (ADR 0011/0013).
    Task<IReadOnlyList<ProcessManagerEventEnvelope>> ReadProcessManagerStreamAsync(
        StreamId streamId,
        int fromVersion = 0,
        CancellationToken ct = default);

    // Streams every stored event on non-PM streams in global_position order,
    // starting after fromPosition (exclusive). Pass 0 to read from the start.
    // Projections and the replayer drive off this; fromPosition is the resume
    // checkpoint. PM-prefixed streams are excluded (ADR 0013): projections
    // derive workflow state from aggregate events, never from PM streams.
    // Rows become visible in global_position commit order (ADR 0044), so a gap
    // this read observes is permanent (a rolled-back append burns its positions)
    // and never fills in later. Tracking a high-water mark over committed reads
    // is safe: nothing surfaces below one.
    IAsyncEnumerable<EventEnvelope> ReadAllAsync(
        long fromPosition,
        CancellationToken ct = default);

    // Streams only the given tenant's events on non-PM streams in global_position
    // order, in the window (fromPosition, toPositionInclusive], mirroring ReadAllAsync
    // with a tenant predicate and an inclusive ceiling. A per-tenant rebuild replays one
    // tenant's events up to a captured checkpoint and no further, so the rebuild never
    // reaches events the projection has not globally processed.
    // Same commit-order visibility as ReadAllAsync (ADR 0044): rows surface in
    // global_position commit order, an observed gap is permanent (a rolled-back
    // append), and a high-water mark over committed reads is safe.
    IAsyncEnumerable<EventEnvelope> ReadAllForTenantAsync(
        TenantId tenant,
        long fromPosition,
        long toPositionInclusive,
        CancellationToken ct = default);
}
