using EventSourcingCqrs.Domain.Abstractions;
using Microsoft.Extensions.Logging;

namespace EventSourcingCqrs.Application;

// The snapshotting repository (Chapter 12): a drop-in IEventStoreRepository that loads a memento and
// replays only the tail from its version, and captures a fresh memento when a save crosses a snapshot
// interval. It wraps the same append path EventStoreRepository uses; the snapshot is a cache over full
// replay, never a source of truth, so a missing or schema-mismatched memento falls back to a full
// replay with no error. Constrained to aggregates that expose the snapshot seam
// (ISnapshotSource<TSnapshot>), so it is registered per root only where a memento type exists.
public sealed class SnapshottingEventStoreRepository<TAggregate, TSnapshot> : IEventStoreRepository<TAggregate>
    where TAggregate : AggregateRoot, ISnapshotSource<TSnapshot>, new()
{
    private readonly EventStoreRepository<TAggregate> _repository;
    private readonly ISnapshotStore _snapshotStore;
    private readonly int _snapshotSchemaVersion;
    private readonly ILogger<SnapshottingEventStoreRepository<TAggregate, TSnapshot>> _logger;
    private readonly int _snapshotInterval;

    public SnapshottingEventStoreRepository(
        IEventStore store,
        ICommandContextAccessor accessor,
        ICurrentTenantAccessor tenantAccessor,
        ICurrentEventSchemaVersions currentVersions,
        ISnapshotStore snapshotStore,
        int snapshotSchemaVersion,
        ILogger<SnapshottingEventStoreRepository<TAggregate, TSnapshot>> logger,
        int snapshotInterval = 50)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(accessor);
        ArgumentNullException.ThrowIfNull(tenantAccessor);
        ArgumentNullException.ThrowIfNull(currentVersions);
        ArgumentNullException.ThrowIfNull(snapshotStore);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentOutOfRangeException.ThrowIfNegative(snapshotSchemaVersion);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(snapshotInterval);
        _repository = new EventStoreRepository<TAggregate>(store, accessor, tenantAccessor, currentVersions);
        _snapshotStore = snapshotStore;
        _snapshotSchemaVersion = snapshotSchemaVersion;
        _logger = logger;
        _snapshotInterval = snapshotInterval;
    }

    public async Task<TAggregate?> LoadAsync(Guid id, CancellationToken ct)
    {
        var streamId = _repository.StreamFor(id);
        var restored = await TryRestoreAsync(streamId, id, ct);
        // Receipt checks and reading the event stream are authoritative. Keep
        // them outside the snapshot fallback so failures propagate unchanged.
        var loaded = await _repository.ReplayAsync(streamId, restored, ct);
        if (restored is null || loaded is not null) return loaded;

        _logger.LogWarning(
            "Snapshot version {Version} is missing from {StreamId}. Replaying the full stream.",
            restored.Version, streamId.Value);
        return await _repository.ReplayAsync(streamId, restored: null, ct);
    }

    private async Task<TAggregate?> TryRestoreAsync(StreamId streamId, Guid id, CancellationToken ct)
    {
        try
        {
            var snapshot = await _snapshotStore.LoadAsync<TSnapshot>(streamId, _snapshotSchemaVersion, ct);
            if (snapshot is null) return null;
            if (snapshot.StreamVersion <= 0)
                throw new InvalidDataException("A snapshot must represent at least one committed event.");

            var restored = new TAggregate();
            restored.RestoreFrom(snapshot.Snapshot, snapshot.StreamVersion);
            if (restored.Id != id || restored.Version != snapshot.StreamVersion)
                throw new InvalidDataException("The restored aggregate does not match the snapshot identity or version.");
            return restored;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Cannot restore snapshot for {StreamId}. Replaying the full stream.", streamId.Value);
            return null;
        }
    }

    public async Task SaveAsync(TAggregate aggregate, CancellationToken ct)
    {
        var append = await _repository.AppendPendingAsync(aggregate, ct);
        // Never label later, unsaved changes with the version of an earlier append.
        if (append is { } saved && aggregate.Version == saved.After
            && saved.After / _snapshotInterval > saved.Before / _snapshotInterval)
        {
            await CaptureAsync(saved.Stream, aggregate, saved.After, ct);
        }
    }

    // Best-effort capture (Chapter 12): the append above already committed, so a snapshot failure is
    // logged and swallowed rather than surfaced. Cancellation is not a snapshot failure and still
    // propagates, so a cancelled command does not silently continue.
    private async Task CaptureAsync(StreamId streamId, TAggregate aggregate, int postVersion, CancellationToken ct)
    {
        try
        {
            await _snapshotStore.SaveAsync(
                streamId, aggregate.ToSnapshot(), postVersion, _snapshotSchemaVersion, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Snapshot capture failed for stream {StreamId} at version {Version}; the append is "
                + "durable and the command succeeds.",
                streamId.Value,
                postVersion);
        }
    }
}
