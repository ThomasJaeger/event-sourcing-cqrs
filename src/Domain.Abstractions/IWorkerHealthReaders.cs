namespace EventSourcingCqrs.Domain.Abstractions;

// Read models and dispatch may live on different engines. These observations
// never claim a row, deliver an event, or move a checkpoint.
public interface IConsumerProgressReader
{
    Task<IReadOnlyList<ConsumerProgress>> ReadProgressAsync(CancellationToken ct);
}

public sealed record ConsumerProgress(string Name, long Position, DateTimeOffset? LastSuccessUtc);

public interface IDispatchHealthReader
{
    // Native subscriptions resume from a read-model checkpoint. Relational
    // queues track completion on the outbox rows themselves.
    string? CheckpointName => null;
    Task<DispatchHealth> ReadDispatchAsync(ConsumerProgress? checkpoint, CancellationToken ct);
}

public sealed record DispatchHealth(
    string Source,
    long? PendingPosition,
    DateTimeOffset? PendingSinceUtc,
    DateTimeOffset? LastSuccessUtc,
    long? Quarantined,
    int? Attempts = null,
    DateTimeOffset? RetryAtUtc = null,
    bool Incomplete = false);

public interface IScheduleHealthReader
{
    Task<ScheduleHealth> ReadScheduleAsync(CancellationToken ct);
}

public sealed record ScheduleHealth(long Overdue, DateTimeOffset? OldestDueUtc, long Quarantined);
