using EventSourcingCqrs.Domain.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace EventSourcingCqrs.TestInfrastructure;

// Seed through the host's actual write schema. The last event supplies the
// causation metadata for tests that resume a workflow partway through.
public sealed class HostEventSeed(IServiceProvider services, DateTime occurredUtc, string source)
{
    private readonly IEventStore _store = services.GetRequiredService<IEventStore>();
    private readonly ICurrentEventSchemaVersions _schemas = services.GetRequiredService<ICurrentEventSchemaVersions>();

    public async Task<EventMetadata> AppendAsync(
        StreamId stream, IReadOnlyList<IDomainEvent> events, TenantId? tenant = null,
        Guid? correlationId = null, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfZero(events.Count);
        var batch = new EventEnvelope[events.Count];
        for (var i = 0; i < events.Count; i++)
        {
            var metadata = new EventMetadata(Guid.NewGuid(), correlationId ?? Guid.NewGuid(),
                Guid.NewGuid(), Guid.Empty, source, occurredUtc, tenant ?? WellKnownTenants.Default);
            batch[i] = EventEnvelope.ForAppend(stream, i + 1, events[i], metadata, _schemas);
        }
        await _store.AppendAsync(stream, 0, batch, ct);
        return batch[^1].Metadata;
    }
}
