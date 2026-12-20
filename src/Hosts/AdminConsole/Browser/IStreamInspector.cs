namespace EventSourcingCqrs.Hosts.AdminConsole.Browser;

// The first lookup captures an upper bound. Earlier and Later must carry it
// forward. Payloads and order reconstruction are separate, explicit reads.
public interface IStreamInspector
{
    Task<StreamInspectionResult> InspectStreamAsync(string streamIdInput, CancellationToken ct)
        => InspectStreamAsync(streamIdInput, requestedVersion: null, upperVersion: null, ct);

    Task<StreamInspectionResult> InspectStreamAsync(
        string streamIdInput, string? requestedVersion, int? upperVersion, CancellationToken ct);

    Task<string> ReadPayloadAsync(string streamId, int version, CancellationToken ct);
    Task<OrderChange?> ReadOrderChangeAsync(string streamId, int version, CancellationToken ct);
}
