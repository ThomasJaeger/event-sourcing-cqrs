using System.Globalization;
using EventSourcingCqrs.Domain.Abstractions;

namespace EventSourcingCqrs.Projections.Infrastructure;

public sealed record WorkerHealthPolicy(TimeSpan AlertAfter)
{
    public static WorkerHealthPolicy FromSeconds(string? value)
    {
        if (value is null) return new(TimeSpan.FromMinutes(1));
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds > 0)
            return new(TimeSpan.FromSeconds(seconds));
        throw new InvalidOperationException("WorkerHealth:AlertAfterSeconds must be a positive integer.");
    }
}

public sealed record WorkerHealth(
    DateTimeOffset ObservedUtc,
    TimeSpan AlertAfter,
    DispatchHealth Dispatch,
    ScheduleHealth Scheduled,
    IReadOnlyList<ConsumerProgress> Consumers)
{
    public TimeSpan? OldestDispatchAge => Age(Dispatch.PendingSinceUtc);
    public TimeSpan? OldestOverdueAge => Age(Scheduled.OldestDueUtc);
    public bool NeedsAttention => Dispatch.Quarantined > 0 || Scheduled.Quarantined > 0
        || OldestDispatchAge >= AlertAfter || OldestOverdueAge >= AlertAfter;

    // An idle worker needs no intervention, even when every checkpoint is old.
    public string Status => NeedsAttention ? "Attention"
        : Dispatch.Incomplete ? "Unknown"
        : Dispatch.PendingPosition is not null || Scheduled.Overdue > 0 ? "Processing" : "Idle";

    private TimeSpan? Age(DateTimeOffset? since)
        => since is null ? null : since > ObservedUtc ? TimeSpan.Zero : ObservedUtc - since.Value;
}

public sealed class WorkerHealthReader(
    IDispatchHealthReader dispatch,
    IScheduleHealthReader schedule,
    IConsumerProgressReader progress,
    WorkerHealthPolicy policy,
    TimeProvider clock)
{
    public async Task<WorkerHealth> ReadAsync(CancellationToken ct)
    {
        var consumers = await progress.ReadProgressAsync(ct);
        var subscription = dispatch.CheckpointName is { } name
            ? consumers.FirstOrDefault(c => c.Name == name) : null;
        var pending = await dispatch.ReadDispatchAsync(subscription, ct);
        var due = await schedule.ReadScheduleAsync(ct);
        return new WorkerHealth(clock.GetUtcNow(), policy.AlertAfter, pending, due, consumers);
    }
}
