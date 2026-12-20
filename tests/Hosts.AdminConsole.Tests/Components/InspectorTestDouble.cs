using EventSourcingCqrs.Hosts.AdminConsole.Browser;

namespace EventSourcingCqrs.Hosts.AdminConsole.Tests.Components;

internal abstract class InspectorTestDouble : IStreamInspector
{
    public abstract Task<StreamInspectionResult> InspectStreamAsync(
        string id, string? requestedVersion, int? upperVersion, CancellationToken ct);

    public virtual Task<string> ReadPayloadAsync(string streamId, int version, CancellationToken ct)
        => throw new InvalidOperationException("Unexpected payload request.");

    public virtual Task<OrderChange?> ReadOrderChangeAsync(string streamId, int version, CancellationToken ct)
        => Task.FromResult<OrderChange?>(null);
}
