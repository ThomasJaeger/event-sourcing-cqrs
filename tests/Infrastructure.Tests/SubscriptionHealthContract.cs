using EventSourcingCqrs.Domain.Abstractions;
using EventSourcingCqrs.EventStore.ContractTests;
using FluentAssertions;

namespace EventSourcingCqrs.Infrastructure.Tests;

internal static class SubscriptionHealthContract
{
    public static async Task VerifyAsync(IEventStore store, IDispatchHealthReader reader)
    {
        var empty = await reader.ReadDispatchAsync(null, default);
        empty.PendingPosition.Should().BeNull();
        empty.Incomplete.Should().BeFalse();
        var stream = ContractEnvelopes.NewStreamId();
        var pm = ContractEnvelopes.NewProcessManagerStreamId();
        await store.AppendAsync(stream, 0, [ContractEnvelopes.Build(stream, 1, new ContractOrderNoted("one"))], default);
        var original = (await store.ReadStreamAsync(stream)).Single();
        var pending = await reader.ReadDispatchAsync(null, default);
        pending.PendingPosition.Should().Be(original.GlobalPosition);
        pending.PendingSinceUtc.Should().NotBeNull();
        pending.PendingSinceUtc!.Value.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
        pending.Quarantined.Should().BeNull();

        await store.AppendProcessManagerEventsAsync(pm, 0,
            [ContractEnvelopes.BuildProcessManager(pm, 1, new ContractStepRecorded(1))], default);
        var checkpoint = new ConsumerProgress(reader.CheckpointName!, original.GlobalPosition, DateTimeOffset.UnixEpoch);
        var quiet = await reader.ReadDispatchAsync(checkpoint, default);
        quiet.PendingPosition.Should().BeNull();
        quiet.Incomplete.Should().BeFalse();
        quiet.LastSuccessUtc.Should().Be(DateTimeOffset.UnixEpoch);

        await store.AppendAsync(stream, 1, [ContractEnvelopes.Build(stream, 2, new ContractOrderNoted("two"))], default);
        var second = (await store.ReadStreamAsync(stream, 1)).Single();
        (await reader.ReadDispatchAsync(checkpoint, default)).PendingPosition.Should().Be(second.GlobalPosition);
        (await reader.ReadDispatchAsync(null, default)).PendingPosition.Should().Be(original.GlobalPosition);
        var caughtUp = await reader.ReadDispatchAsync(checkpoint with { Position = second.GlobalPosition }, default);
        caughtUp.PendingPosition.Should().BeNull();
        caughtUp.Incomplete.Should().BeFalse();
    }
}
