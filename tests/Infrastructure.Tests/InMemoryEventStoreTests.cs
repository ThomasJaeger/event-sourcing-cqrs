// Tests in this file exercise the IEventStore contract without going through any aggregate.
// Envelopes are built inline. Domain-level testing lives in Domain.Tests.

using EventSourcingCqrs.Domain.Abstractions;
using EventSourcingCqrs.Infrastructure.EventStore.InMemory;
using FluentAssertions;
using Xunit;

namespace EventSourcingCqrs.Infrastructure.Tests;

public class InMemoryEventStoreTests
{
    private static readonly StreamId Stream = StreamId.Parse("test:11111111111111111111111111111111");
    private static readonly DateTime At = new(2026, 5, 11, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task AppendAsync_then_ReadStreamAsync_round_trip_preserves_order_and_count()
    {
        var store = new InMemoryEventStore();
        var envelopes = BuildEnvelopes(Stream, count: 3, baseVersion: 0);

        await store.AppendAsync(Stream, expectedVersion: 0, envelopes, CancellationToken.None);
        var read = await store.ReadStreamAsync(Stream, fromVersion: 0, CancellationToken.None);

        read.Should().HaveCount(3);
        read.Select(e => e.StreamVersion).Should().Equal(1, 2, 3);
        // The store stamps GlobalPosition on append; write-path envelopes carry 0.
        read.Select(e => e.GlobalPosition).Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task ReadAllAsync_returns_events_across_streams_in_global_position_order()
    {
        var store = new InMemoryEventStore();
        var streamA = StreamId.Parse("test:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        var streamB = StreamId.Parse("test:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb");
        await store.AppendAsync(
            streamA, expectedVersion: 0,
            BuildEnvelopes(streamA, count: 2, baseVersion: 0), CancellationToken.None);
        await store.AppendAsync(
            streamB, expectedVersion: 0,
            BuildEnvelopes(streamB, count: 2, baseVersion: 0), CancellationToken.None);

        var all = new List<EventEnvelope>();
        await foreach (var envelope in store.ReadAllAsync(0, CancellationToken.None))
        {
            all.Add(envelope);
        }

        all.Select(e => e.GlobalPosition).Should().Equal(1, 2, 3, 4);
        all.Select(e => e.StreamId).Should().Equal(streamA, streamA, streamB, streamB);
    }

    [Fact]
    public async Task AppendAsync_throws_ConcurrencyException_on_stale_expectedVersion()
    {
        var store = new InMemoryEventStore();
        var first = BuildEnvelopes(Stream, count: 1, baseVersion: 0);
        var second = BuildEnvelopes(Stream, count: 1, baseVersion: 0);
        await store.AppendAsync(Stream, expectedVersion: 0, first, CancellationToken.None);

        var act = async () =>
            await store.AppendAsync(Stream, expectedVersion: 0, second, CancellationToken.None);
        var ex = (await act.Should().ThrowAsync<ConcurrencyException>()).Which;

        ex.StreamId.Should().Be(Stream);
        ex.ExpectedVersion.Should().Be(0);
    }

    [Fact]
    public async Task ReadStreamAsync_with_fromVersion_returns_tail()
    {
        var store = new InMemoryEventStore();
        await store.AppendAsync(
            Stream,
            expectedVersion: 0,
            BuildEnvelopes(Stream, count: 3, baseVersion: 0),
            CancellationToken.None);

        var read = await store.ReadStreamAsync(Stream, fromVersion: 2, CancellationToken.None);

        read.Should().HaveCount(1);
        read[0].StreamVersion.Should().Be(3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reader_can_pause_while_a_writer_appends(bool scoped)
    {
        var store = new InMemoryEventStore();
        await store.AppendAsync(Stream, 0, BuildEnvelopes(Stream, 2, 0), default);
        var feed = scoped
            ? store.ReadAllForTenantAsync(WellKnownTenants.Default, 0, long.MaxValue, default)
            : store.ReadAllAsync(0, default);
        await using var reader = feed.GetAsyncEnumerator();
        (await reader.MoveNextAsync()).Should().BeTrue();
        reader.Current.GlobalPosition.Should().Be(1);

        await store.AppendAsync(Stream, 2, BuildEnvelopes(Stream, 1, 2), default);
        (await reader.MoveNextAsync()).Should().BeTrue();
        reader.Current.GlobalPosition.Should().Be(2);
        (await reader.MoveNextAsync()).Should().BeFalse();
        (await store.ReadAllAsync(2, default).SingleAsync()).GlobalPosition.Should().Be(3);
    }

    [Fact]
    public async Task An_already_cancelled_append_never_commits()
    {
        var store = new InMemoryEventStore();
        var cancelled = new CancellationToken(canceled: true);
        Func<Task> append = () => store.AppendAsync(Stream, 0, BuildEnvelopes(Stream, 1, 0), cancelled);
        await append.Should().ThrowAsync<OperationCanceledException>();
        (await store.ReadStreamAsync(Stream)).Should().BeEmpty();
    }

    private static IReadOnlyList<EventEnvelope> BuildEnvelopes(StreamId streamId, int count, int baseVersion)
    {
        var envelopes = new EventEnvelope[count];
        for (int i = 0; i < count; i++)
        {
            var eventId = Guid.NewGuid();
            var metadata = new EventMetadata(
                EventId: eventId,
                CorrelationId: Guid.Empty,
                CausationId: Guid.Empty,
                ActorId: Guid.Empty,
                Source: "test",
                OccurredUtc: At,
                Tenant: WellKnownTenants.Default);
            envelopes[i] = new EventEnvelope(
                StreamId: streamId,
                StreamVersion: baseVersion + i + 1,
                EventId: eventId,
                EventType: nameof(TestEvent),
                EventVersion: 1,
                Payload: new TestEvent(),
                Metadata: metadata,
                OccurredUtc: At,
                GlobalPosition: 0);
        }
        return envelopes;
    }

    private sealed record TestEvent : IDomainEvent;
}
