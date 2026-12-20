using EventSourcingCqrs.Domain.Abstractions;
using KurrentDB.Client;

namespace EventSourcingCqrs.Infrastructure.EventStore.Kurrent;

public sealed class KurrentDispatchHealthReader(KurrentDBClient client) : IDispatchHealthReader
{
    public string CheckpointName => KurrentSubscriptionService.CheckpointName;

    public async Task<DispatchHealth> ReadDispatchAsync(ConsumerProgress? checkpoint, CancellationToken ct)
    {
        var position = checkpoint?.Position ?? 0;
        var start = position == 0 ? Position.Start : new Position((ulong)position, (ulong)position);
        // ReadAll is inclusive. At most one returned record can be the event
        // already on the checkpoint. Skip it before testing the first pending record.
        var read = client.ReadAllAsync(Direction.Forwards, start,
            StreamFilter.RegularExpression(KurrentEventStore.AggregateFeedStreamFilter),
            maxCount: 2, cancellationToken: ct);
        await foreach (var resolved in read.WithCancellation(ct).ConfigureAwait(false))
        {
            var commit = checked((long)resolved.Event.Position.CommitPosition);
            if (commit <= position) continue;
            var recorded = DateTime.SpecifyKind(resolved.Event.Created, DateTimeKind.Utc);
            return new DispatchHealth("KurrentDB subscription", commit, recorded, checkpoint?.LastSuccessUtc, null);
        }
        return new DispatchHealth("KurrentDB subscription", null, null, checkpoint?.LastSuccessUtc, null);
    }
}
