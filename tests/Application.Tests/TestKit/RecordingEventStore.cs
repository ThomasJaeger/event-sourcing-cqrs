using EventSourcingCqrs.Domain.Abstractions;

namespace EventSourcingCqrs.Application.Tests.TestKit;

// Observe the replay boundary, fail an aggregate write before persistence, or
// run a callback between a durable append and the caller's acknowledgement.
internal sealed class RecordingEventStore : IEventStore
{
    private readonly IEventStore _inner;

    public RecordingEventStore(IEventStore inner)
    {
        _inner = inner;
    }

    public List<int> ReadFromVersions { get; } = [];

    public Exception? AppendFailure { get; set; }
    public Action? AfterAppend { get; set; }
    public Func<int, Task>? BeforeReadAsync { get; init; }

    public int? LastReadFromVersion => ReadFromVersions.Count == 0 ? null : ReadFromVersions[^1];

    public async Task<IReadOnlyList<EventEnvelope>> ReadStreamAsync(
        StreamId streamId, int fromVersion = 0, CancellationToken ct = default)
    {
        ReadFromVersions.Add(fromVersion);
        if (BeforeReadAsync is { } beforeRead) await beforeRead(fromVersion);
        return await _inner.ReadStreamAsync(streamId, fromVersion, ct);
    }

    public async Task AppendAsync(
        StreamId streamId, int expectedVersion, IReadOnlyList<EventEnvelope> events, CancellationToken ct)
    {
        if (AppendFailure is { } failure) throw failure;
        await _inner.AppendAsync(streamId, expectedVersion, events, ct);
        AfterAppend?.Invoke();
    }

    public async Task AppendProcessManagerEventsAsync(
        StreamId streamId,
        int expectedVersion,
        IReadOnlyList<ProcessManagerEventEnvelope> events,
        CancellationToken ct)
    {
        await _inner.AppendProcessManagerEventsAsync(streamId, expectedVersion, events, ct);
        AfterAppend?.Invoke();
    }

    public Task<IReadOnlyList<ProcessManagerEventEnvelope>> ReadProcessManagerStreamAsync(
        StreamId streamId, int fromVersion = 0, CancellationToken ct = default)
        => _inner.ReadProcessManagerStreamAsync(streamId, fromVersion, ct);

    public IAsyncEnumerable<EventEnvelope> ReadAllAsync(long fromPosition, CancellationToken ct = default)
        => _inner.ReadAllAsync(fromPosition, ct);

    public IAsyncEnumerable<EventEnvelope> ReadAllForTenantAsync(
        TenantId tenant, long fromPosition, long toPositionInclusive, CancellationToken ct = default)
        => _inner.ReadAllForTenantAsync(tenant, fromPosition, toPositionInclusive, ct);
}
