using System.Runtime.CompilerServices;
using EventSourcingCqrs.Domain.Abstractions;

namespace EventSourcingCqrs.Infrastructure.EventStore.InMemory;

public sealed class InMemoryEventStore : IEventStore
{
    // One critical section covers the version check, position allocation and
    // publication of a whole batch. Readers copy under the same lock and release
    // it before returning to a consumer that may await or append another event.
    private readonly Lock _gate = new();
    private readonly Dictionary<StreamId, List<EventEnvelope>> _streams = [];
    private readonly Dictionary<StreamId, List<ProcessManagerEventEnvelope>> _pmStreams = [];

    // PM events share the same position sequence as aggregate events but never
    // enter the feed (ADR 0013). The first committed event draws position 1.
    private readonly List<EventEnvelope> _global = [];
    private long _nextGlobalPosition = 1;

    public Task AppendAsync(
        StreamId streamId,
        int expectedVersion,
        IReadOnlyList<EventEnvelope> events,
        CancellationToken ct)
    {
        var batch = EventAppend.Prepare(streamId, expectedVersion, events);
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            if (batch.Length == 0) return Task.CompletedTask;
            var stream = StreamForAppend(_streams, streamId, expectedVersion);
            foreach (var envelope in batch)
            {
                var positioned = envelope with { GlobalPosition = _nextGlobalPosition++ };
                stream.Add(positioned);
                _global.Add(positioned);
            }
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<EventEnvelope>> ReadStreamAsync(
        StreamId streamId,
        int fromVersion = 0,
        CancellationToken ct = default)
        => ReadAsync(_streams, streamId, fromVersion, ct);

    public IAsyncEnumerable<EventEnvelope> ReadAllAsync(
        long fromPosition, CancellationToken ct = default)
        => ReadWindowAsync(null, fromPosition, long.MaxValue, ct);

    public IAsyncEnumerable<EventEnvelope> ReadAllForTenantAsync(
        TenantId tenant, long fromPosition, long toPositionInclusive, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        return ReadWindowAsync(tenant, fromPosition, toPositionInclusive, ct);
    }

    private async IAsyncEnumerable<EventEnvelope> ReadWindowAsync(
        TenantId? tenant, long fromPosition, long toPositionInclusive,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        EventEnvelope[] snapshot;
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            snapshot = _global.Where(e => e.GlobalPosition > fromPosition
                && e.GlobalPosition <= toPositionInclusive
                && (tenant is null || e.Metadata.Tenant == tenant)).ToArray();
        }

        foreach (var envelope in snapshot)
        {
            ct.ThrowIfCancellationRequested();
            yield return envelope;
        }
    }

    public Task AppendProcessManagerEventsAsync(
        StreamId streamId,
        int expectedVersion,
        IReadOnlyList<ProcessManagerEventEnvelope> events,
        CancellationToken ct)
    {
        var batch = EventAppend.Prepare(streamId, expectedVersion, events);
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            if (batch.Length == 0) return Task.CompletedTask;
            var stream = StreamForAppend(_pmStreams, streamId, expectedVersion);
            foreach (var envelope in batch)
                stream.Add(envelope with { GlobalPosition = _nextGlobalPosition++ });
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ProcessManagerEventEnvelope>> ReadProcessManagerStreamAsync(
        StreamId streamId,
        int fromVersion = 0,
        CancellationToken ct = default)
    {
        if (!streamId.Value.StartsWith(StreamPrefixes.ProcessManagerPrefix, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "ReadProcessManagerStreamAsync requires a process-manager stream id " +
                $"(pm- prefix); got '{streamId}'.",
                nameof(streamId));
        }

        return ReadAsync(_pmStreams, streamId, fromVersion, ct);
    }

    private static List<T> StreamForAppend<T>(
        Dictionary<StreamId, List<T>> streams, StreamId streamId, int expectedVersion)
    {
        streams.TryGetValue(streamId, out var stream);
        if ((stream?.Count ?? 0) != expectedVersion)
            throw new ConcurrencyException(streamId, expectedVersion);
        return stream ?? (streams[streamId] = []);
    }

    private Task<IReadOnlyList<T>> ReadAsync<T>(
        Dictionary<StreamId, List<T>> streams, StreamId streamId, int fromVersion, CancellationToken ct)
    {
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<T>>(streams.TryGetValue(streamId, out var stream)
                ? stream.Skip(fromVersion).ToArray()
                : []);
        }
    }
}
