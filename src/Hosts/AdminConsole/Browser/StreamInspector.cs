using System.Text.Json;
using EventSourcingCqrs.Application.Queries.Sales;
using EventSourcingCqrs.Domain.Abstractions;
using EventSourcingCqrs.Domain.Sales.Events;

namespace EventSourcingCqrs.Hosts.AdminConsole.Browser;

// The single implementation of IStreamInspector. It reads one aggregate stream through IEventStore and
// shapes it for operator display. The checks run in a fixed precedence, each guarding the next: parse
// first, so a malformed id never reaches the store; then the pm-prefix pre-detection, so a process-manager
// stream returns ProcessManagerUnsupported before ReadStreamAsync would throw UnknownEventTypeException on
// a PM event type the aggregate registry does not hold; then the read. The payload is re-serialized against
// its runtime type with the same JsonSerializerOptions the store writes with (snake_case,
// TenantIdJsonConverter), so the displayed JSON matches the stored shape. Serializing against the static
// IDomainEvent marker would drop the concrete event's properties.
public sealed class StreamInspector : IStreamInspector
{
    private readonly IEventStore _eventStore;
    private readonly JsonSerializerOptions _jsonOptions;

    public StreamInspector(IEventStore eventStore, JsonSerializerOptions jsonOptions)
    {
        ArgumentNullException.ThrowIfNull(eventStore);
        ArgumentNullException.ThrowIfNull(jsonOptions);
        _eventStore = eventStore;
        _jsonOptions = jsonOptions;
    }

    public async Task<StreamInspectionResult> InspectStreamAsync(string streamIdInput, CancellationToken ct)
    {
        StreamId streamId;
        try
        {
            streamId = StreamId.Parse(streamIdInput);
        }
        catch (ArgumentException)
        {
            return new StreamInspectionResult(StreamInspectionOutcome.InvalidFormat, []);
        }

        // Pre-detect a process-manager stream by the pm- prefix, the same convention the event store
        // filters aggregate reads with (stream_id NOT LIKE 'pm-%'). Returning it as unsupported here keeps
        // the aggregate read from running and throwing on a PM event type the aggregate registry lacks.
        if (streamId.Value.StartsWith(StreamPrefixes.ProcessManagerPrefix, StringComparison.Ordinal))
        {
            return new StreamInspectionResult(StreamInspectionOutcome.ProcessManagerUnsupported, []);
        }

        var envelopes = await _eventStore.ReadStreamAsync(streamId, fromVersion: 0, ct);
        if (envelopes.Count == 0)
        {
            return new StreamInspectionResult(StreamInspectionOutcome.Empty, []);
        }

        var events = new List<InspectedEvent>(envelopes.Count);
        foreach (var envelope in envelopes)
        {
            ct.ThrowIfCancellationRequested();
            events.Add(ToInspectedEvent(envelope));
        }

        var result = new StreamInspectionResult(StreamInspectionOutcome.Found, events);
        if (!streamId.Value.StartsWith("order:", StringComparison.Ordinal)) return result;

        // An operator must still be able to inspect a stream that cannot yield valid order states.
        if (envelopes[0].Payload is not OrderDrafted draft || envelopes[0].StreamId != streamId)
            return result with { HistoryNotice = "The first event does not identify a valid order draft." };
        try
        {
            var history = OrderHistoryReader.Reconstruct(envelopes[0].Metadata.Tenant, draft.OrderId,
                new EventStreamWindow(envelopes, HasMore: false), ct);
            return result with { OrderHistory = history };
        }
        catch (OrderHistoryTooLongException)
        {
            return result with { HistoryNotice = $"State comparison is limited to {OrderHistoryReader.MaxEvents} events." };
        }
        catch (OrderHistoryIncompleteException)
        {
            return result with { HistoryNotice = "The order state could not be reconstructed from this stream." };
        }
    }

    private InspectedEvent ToInspectedEvent(EventEnvelope envelope)
        => new(
            StreamVersion: envelope.StreamVersion,
            EventType: envelope.EventType,
            EventVersion: envelope.EventVersion,
            OccurredUtc: envelope.OccurredUtc,
            GlobalPosition: envelope.GlobalPosition,
            PayloadJson: JsonSerializer.Serialize(envelope.Payload, envelope.Payload.GetType(), _jsonOptions),
            Metadata: envelope.Metadata);
}
