using EventSourcingCqrs.Domain.Abstractions;

namespace EventSourcingCqrs.Application;

// Chapters 8 and 12. Full replay and snapshot-plus-tail share one append path,
// including receipt checks, tenant selection and acknowledgement of pending work.
public sealed class EventStoreRepository<TAggregate> : IEventStoreRepository<TAggregate>
    where TAggregate : AggregateRoot, new()
{
    private readonly IEventStore _store;
    private readonly ICommandContextAccessor _accessor;
    private readonly ICurrentTenantAccessor _tenantAccessor;
    private readonly ICurrentEventSchemaVersions _currentVersions;

    public EventStoreRepository(
        IEventStore store,
        ICommandContextAccessor accessor,
        ICurrentTenantAccessor tenantAccessor,
        ICurrentEventSchemaVersions currentVersions)
    {
        _store = store;
        _accessor = accessor;
        _tenantAccessor = tenantAccessor;
        _currentVersions = currentVersions;
    }

    public Task<TAggregate?> LoadAsync(Guid id, CancellationToken ct)
        => ReplayAsync(StreamFor(id), restored: null, ct);

    internal StreamId StreamFor(Guid id) => StreamId.ForAggregate<TAggregate>(ResolveTenant(), id);

    internal async Task<TAggregate?> ReplayAsync(StreamId streamId, TAggregate? restored, CancellationToken ct)
    {
        // A snapshot can hide the original receipt. Also inspect the tail, which
        // can include a concurrent retry committed since the metadata lookup.
        if (restored is not null)
            await CommittedCommandGuard.CheckAsync(_store, streamId, _accessor.Current, ct);
        var envelopes = await _store.ReadStreamAsync(streamId, restored?.Version ?? 0, ct);
        var firstToApply = 0;
        if (envelopes.Count == 0)
        {
            if (restored is null) return null;

            // An empty tail can also mean the cache is ahead of the restored
            // database. Confirm the boundary in the log before trusting it.
            // Skip that event but apply any newer ones committed between reads.
            envelopes = await _store.ReadStreamAsync(streamId, restored.Version - 1, ct);
            if (envelopes.Count == 0 || envelopes[0].StreamVersion != restored.Version)
                return null;
            firstToApply = 1;
        }

        CommittedCommandGuard.Check(envelopes.Select(e => e.Metadata), _accessor.Current);
        var aggregate = restored ?? new TAggregate();
        for (var i = firstToApply; i < envelopes.Count; i++)
        {
            aggregate.ApplyHistoric(envelopes[i].Payload);
        }
        return aggregate;
    }

    public Task SaveAsync(TAggregate aggregate, CancellationToken ct)
        => AppendPendingAsync(aggregate, ct);

    internal async Task<(StreamId Stream, int Before, int After)?> AppendPendingAsync(
        TAggregate aggregate, CancellationToken ct)
    {
        var events = aggregate.GetUncommittedEvents();
        if (events.Length == 0)
        {
            return null;
        }

        var postVersion = aggregate.Version;
        var expectedVersion = postVersion - events.Length;
        var tenant = ResolveTenant();
        var streamId = StreamId.ForAggregate<TAggregate>(tenant, aggregate.Id);
        var envelopes = BuildEnvelopes(streamId, expectedVersion, events, tenant);
        // Check before append as well: creation handlers do not load, and a
        // concurrent retry may have loaded after the first operation committed.
        await CommittedCommandGuard.CheckAsync(_store, streamId, _accessor.Current, ct);
        try
        {
            await _store.AppendAsync(streamId, expectedVersion, envelopes, ct);
        }
        catch (ConcurrencyException)
        {
            await CommittedCommandGuard.CheckAsync(_store, streamId, _accessor.Current, ct);
            throw;
        }
        aggregate.MarkCommitted(events.Length);
        return (streamId, expectedVersion, postVersion);
    }

    // The tenant is sourced from the accessor, the single source the command bus
    // and the process-manager dispatch loop both set. When it is unset, the
    // no-command-context path falls back to the default tenant (worker writes, the
    // direct-construction tests), while a present command context with no tenant is
    // a dispatch-wiring regression and throws. One resolved tenant feeds both the
    // stream id and the metadata so they cannot disagree.
    private TenantId ResolveTenant()
        => _tenantAccessor.Current
            ?? (_accessor.Current is null ? WellKnownTenants.Default : throw new MissingTenantContextException());

    // Stamps metadata from the current command context, chaining causation
    // across multiple events in the same SaveAsync batch (the first event is
    // caused by the command's CausationCommandId; each subsequent event is
    // caused by the prior event's EventId per Ch 8 line 1066).
    //
    // The no-command-in-flight fallback (accessor.Current is null) stamps
    // Guid.Empty placeholders and "Workers" as source. The path exists for
    // tests that construct EventStoreRepository directly without a command
    // bus on the call stack; production writes always go through the bus.
    private IReadOnlyList<EventEnvelope> BuildEnvelopes(
        StreamId streamId,
        int baseVersion,
        IReadOnlyList<IDomainEvent> events,
        TenantId tenant)
    {
        var context = _accessor.Current;
        var envelopes = new EventEnvelope[events.Count];
        EventMetadata? previous = null;
        for (int i = 0; i < events.Count; i++)
        {
            var @event = events[i];
            EventMetadata metadata;
            if (previous is null)
            {
                metadata = context is null
                    ? BuildFallbackMetadata(tenant)
                    : EventMetadata.ForCommand(context, tenant);
            }
            else
            {
                var occurredUtc = context?.UtcNow().UtcDateTime ?? DateTime.UtcNow;
                metadata = previous.ForCausedEvent(occurredUtc);
            }
            envelopes[i] = EventEnvelope.ForAppend(
                streamId, baseVersion + i + 1, @event, metadata, _currentVersions);
            previous = metadata;
        }
        return envelopes;
    }

    private static EventMetadata BuildFallbackMetadata(TenantId tenant)
        => new(
            EventId: Guid.NewGuid(),
            CorrelationId: Guid.Empty,
            CausationId: Guid.Empty,
            ActorId: Guid.Empty,
            Source: "Workers",
            OccurredUtc: DateTime.UtcNow,
            Tenant: tenant);
}
