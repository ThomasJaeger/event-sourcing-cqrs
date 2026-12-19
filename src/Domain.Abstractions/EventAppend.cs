namespace EventSourcingCqrs.Domain.Abstractions;

// Chapter 8. Validate the entire request before any adapter writes it. Take a copy
// so a caller reusing its list during an await cannot change the validated batch.
// Each engine still checks the expected version against its own durable stream.
public static class EventAppend
{
    public static EventEnvelope[] Prepare(
        StreamId streamId, int expectedVersion, IReadOnlyList<EventEnvelope> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        ValidateTarget(streamId, expectedVersion, processManager: false);
        var batch = events.ToArray();
        for (var i = 0; i < batch.Length; i++)
        {
            var entry = batch[i] ?? throw new ArgumentException("An event is missing.", nameof(events));
            ValidateEntry(streamId, expectedVersion, i, entry.StreamId, entry.StreamVersion,
                entry.EventId, entry.EventVersion, entry.Payload, entry.Metadata);
        }
        return batch;
    }

    public static ProcessManagerEventEnvelope[] Prepare(
        StreamId streamId, int expectedVersion, IReadOnlyList<ProcessManagerEventEnvelope> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        ValidateTarget(streamId, expectedVersion, processManager: true);
        var batch = events.ToArray();
        for (var i = 0; i < batch.Length; i++)
        {
            var entry = batch[i] ?? throw new ArgumentException("An event is missing.", nameof(events));
            ValidateEntry(streamId, expectedVersion, i, entry.StreamId, entry.StreamVersion,
                entry.EventId, entry.EventVersion, entry.Payload, entry.Metadata);
        }
        return batch;
    }

    private static void ValidateTarget(StreamId streamId, int expectedVersion, bool processManager)
    {
        ArgumentNullException.ThrowIfNull(streamId);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedVersion);
        if (streamId.Value.StartsWith(StreamPrefixes.ProcessManagerPrefix, StringComparison.Ordinal) != processManager)
            throw new ArgumentException("The stream prefix does not match the event family.", nameof(streamId));
    }

    private static void ValidateEntry(
        StreamId target, int expectedVersion, int index, StreamId stream, int version,
        Guid eventId, int schemaVersion, object payload, EventMetadata metadata)
    {
        var requiredVersion = (long)expectedVersion + index + 1;
        if (stream != target || version != requiredVersion)
            throw new ArgumentException(
                $"Event {index} must target stream {target} at version {requiredVersion}.", "events");
        if (eventId == Guid.Empty || payload is null)
            throw new ArgumentException($"Event {index} requires an event id and payload.", "events");
        // Both relational schemas persist event_version as SMALLINT.
        if (schemaVersion is < 1 or > short.MaxValue)
            throw new ArgumentException(
                $"Event {index} must have a schema version from 1 to {short.MaxValue}.", "events");
        if (metadata?.Tenant?.Value != target.TenantValue || metadata.EventId != eventId)
            throw new ArgumentException(
                $"Event {index} metadata must match the stream tenant and event id.", "events");
    }
}
