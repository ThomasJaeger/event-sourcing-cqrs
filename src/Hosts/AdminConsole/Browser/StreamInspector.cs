using System.Globalization;
using System.Text.Json;
using EventSourcingCqrs.Application.Queries.Sales;
using EventSourcingCqrs.Domain.Abstractions;
using EventSourcingCqrs.Domain.Sales.Events;

namespace EventSourcingCqrs.Hosts.AdminConsole.Browser;

public sealed class StreamInspector(IEventStreamPageReader reader, JsonSerializerOptions jsonOptions) : IStreamInspector
{
    public async Task<StreamInspectionResult> InspectStreamAsync(
        string streamIdInput, string? requestedVersion, int? upperVersion, CancellationToken ct)
    {
        StreamId stream;
        try
        {
            stream = StreamId.Parse(streamIdInput);
        }
        catch (ArgumentException)
        {
            return new(StreamInspectionOutcome.InvalidFormat, []);
        }

        if (IsProcessManager(stream))
            return new(StreamInspectionOutcome.ProcessManagerUnsupported, []);

        var upper = upperVersion ?? await reader.ReadHeadVersionAsync(stream, ct);
        if (upper == 0) return new(StreamInspectionOutcome.Empty, []);

        var selected = upper;
        var missing = false;
        if (!string.IsNullOrEmpty(requestedVersion))
        {
            if (int.TryParse(requestedVersion, NumberStyles.None, CultureInfo.InvariantCulture, out var target)
                && target >= 1 && target <= upper)
                selected = target;
            else
                missing = true;
        }

        const int size = StreamInspectionResult.PageSize;
        var first = selected - (selected - 1) % size;
        var range = new StreamVersionRange(first, first + Math.Min(size - 1, upper - first));
        var headers = await reader.ReadHeadersAsync(stream, range, ct);
        if (headers.Count != range.Count || headers.Where((item, i) => item.StreamVersion != first + i).Any())
            throw new InvalidOperationException("The captured stream page is incomplete.");

        return new(StreamInspectionOutcome.Found, headers, upper, selected, missing);
    }

    public async Task<string> ReadPayloadAsync(string streamId, int version, CancellationToken ct)
    {
        var stream = ParseAggregate(streamId);
        var rows = await reader.ReadRangeAsync(stream, new(version, version), ct);
        if (rows.Count != 1 || rows[0].StreamId != stream || rows[0].StreamVersion != version)
            throw new InvalidOperationException("The selected event is unavailable.");

        // The interpreted document uses the current schema. The Audit view
        // remains the place to inspect the original stored bytes.
        var payload = rows[0].Payload;
        return JsonSerializer.Serialize(payload, payload.GetType(), jsonOptions);
    }

    public async Task<OrderChange?> ReadOrderChangeAsync(string streamId, int version, CancellationToken ct)
    {
        var stream = ParseAggregate(streamId);
        if (!stream.Value.StartsWith("order:", StringComparison.Ordinal)
            || version is < 1 or > OrderHistoryReader.MaxEvents) return null;

        // Reconstruct only the prefix needed for this comparison. Later
        // appends cannot enter the calculation. Never retain the full history
        // in the component, even for an order within the comparison limit.
        var rows = await reader.ReadRangeAsync(stream, new(1, version), ct);
        if (rows.Count != version || rows[0].StreamId != stream || rows[0].Payload is not OrderDrafted draft)
            return null;
        try
        {
            var history = OrderHistoryReader.Reconstruct(rows[0].Metadata.Tenant, draft.OrderId,
                new EventStreamWindow(rows, HasMore: false), ct);
            if (history is null) return null;
            return new OrderChange(version == 1 ? null : history.Steps[^2], history.Steps[^1]);
        }
        catch (OrderHistoryIncompleteException)
        {
            return null;
        }
    }

    private static StreamId ParseAggregate(string id)
    {
        var stream = StreamId.Parse(id);
        if (IsProcessManager(stream)) throw new ArgumentException("Expected an aggregate stream.", nameof(id));
        return stream;
    }

    private static bool IsProcessManager(StreamId stream)
        => stream.Value.StartsWith(StreamPrefixes.ProcessManagerPrefix, StringComparison.Ordinal);
}
