using EventSourcingCqrs.Domain.Abstractions;
using EventSourcingCqrs.Projections.Infrastructure;
using FluentAssertions;
using Xunit;

namespace EventSourcingCqrs.Projections.Tests;

public class WorkerHealthTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(10);
    private static readonly WorkerHealth Idle = new(Now, TimeSpan.FromMinutes(1),
        new DispatchHealth("outbox", null, null, Now.AddDays(-5), 0),
        new ScheduleHealth(0, null, 0), [new("projection", 1, Now.AddDays(-9))]);

    [Fact]
    public void Only_eligible_work_or_quarantine_can_alarm()
    {
        Idle.Status.Should().Be("Idle");
        Idle.NeedsAttention.Should().BeFalse();
        var fresh = Idle with { Dispatch = Idle.Dispatch with { PendingPosition = 42, PendingSinceUtc = Now.AddSeconds(-59) } };
        fresh.Status.Should().Be("Processing");
        fresh.NeedsAttention.Should().BeFalse();
        var blocked = fresh with { ObservedUtc = Now.AddSeconds(1) };
        blocked.Status.Should().Be("Attention");
        blocked.OldestDispatchAge.Should().Be(TimeSpan.FromMinutes(1));
        (Idle with { Scheduled = new ScheduleHealth(1, Now.AddMinutes(-1), 0) }).NeedsAttention.Should().BeTrue();
        (Idle with { Scheduled = new ScheduleHealth(0, null, 1) }).NeedsAttention.Should().BeTrue();
        (Idle with { Dispatch = Idle.Dispatch with { Quarantined = 1 } }).NeedsAttention.Should().BeTrue();
        (Idle with { Dispatch = Idle.Dispatch with { Incomplete = true } }).Status.Should().Be("Unknown");
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("5m")]
    public void Bad_thresholds_are_rejected_at_composition(string value)
    {
        var parse = () => WorkerHealthPolicy.FromSeconds(value);
        parse.Should().Throw<InvalidOperationException>();
        WorkerHealthPolicy.FromSeconds(null).AlertAfter.Should().Be(TimeSpan.FromMinutes(1));
        WorkerHealthPolicy.FromSeconds("75").AlertAfter.Should().Be(TimeSpan.FromSeconds(75));
    }
}
