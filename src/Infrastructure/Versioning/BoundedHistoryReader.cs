using System.Text.Json;
using EventSourcingCqrs.Domain.Abstractions;

namespace EventSourcingCqrs.Infrastructure.Versioning;

// Reuse the page reader for engines without a dedicated prefix query. Capture
// the upper version before reading, so a concurrent append cannot change either
// the returned prefix or HasMore. An ownership check requests just version one.
public sealed class BoundedHistoryReader(IEventStreamPageReader pages) : IBoundedEventStreamReader
{
    public async Task<EventStreamWindow> ReadAsync(StreamId streamId, int maxEvents, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(streamId);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEvents, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxEvents, StreamVersionRange.MaxCount);
        ct.ThrowIfCancellationRequested();

        var head = await pages.ReadHeadVersionAsync(streamId, ct);
        if (head == 0) return new EventStreamWindow([], false);

        var range = new StreamVersionRange(1, Math.Min(maxEvents, head));
        try
        {
            var events = await pages.ReadRangeAsync(streamId, range, ct);
            if (events.Count != range.Count || events.Where((e, i) =>
                e.StreamId != streamId || e.StreamVersion != i + 1 || e.Payload is null).Any())
                throw new EventStreamReadException(new InvalidDataException("Incomplete event history."));

            return new EventStreamWindow(events, head > maxEvents);
        }
        catch (Exception ex) when (ex is UnknownEventTypeException or UnknownEventSchemaVersionException
            or JsonException or InvalidCastException or FormatException or KeyNotFoundException)
        {
            throw new EventStreamReadException(ex);
        }
    }
}
