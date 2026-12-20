namespace EventSourcingCqrs.Domain.Abstractions;

// Inspection pins a stream's upper version once, then seeks directly to an
// inclusive version range. Pages carry no domain payloads. A selected event
// or a bounded order comparison can request the matching envelopes separately.
public interface IEventStreamPageReader
{
    Task<int> ReadHeadVersionAsync(StreamId stream, CancellationToken ct);
    Task<IReadOnlyList<EventHeader>> ReadHeadersAsync(StreamId stream, StreamVersionRange range, CancellationToken ct);
    Task<IReadOnlyList<EventEnvelope>> ReadRangeAsync(StreamId stream, StreamVersionRange range, CancellationToken ct);
}

public sealed record EventHeader(
    int StreamVersion, string EventType, int EventVersion, DateTime OccurredUtc,
    long GlobalPosition, EventMetadata Metadata);

public sealed record StreamVersionRange
{
    public const int MaxCount = 500;
    public int First { get; }
    public int Last { get; }
    public int Count => Last - First + 1;

    public StreamVersionRange(int first, int last)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(first, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(last, first);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(last - first, MaxCount, nameof(last));
        First = first;
        Last = last;
    }
}
