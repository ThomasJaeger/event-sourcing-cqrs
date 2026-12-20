using System.Text.Json;
using EventSourcingCqrs.Application.Queries.Sales;
using EventSourcingCqrs.Domain.Abstractions;
using EventSourcingCqrs.Domain.Sales;
using EventSourcingCqrs.Domain.Sales.Events;
using EventSourcingCqrs.Infrastructure.Versioning;
using FluentAssertions;
using Xunit;

namespace EventSourcingCqrs.Infrastructure.Tests.Versioning;

public sealed class BoundedHistoryReaderTests
{
    private readonly TenantId _tenant = TenantId.From(Guid.NewGuid());
    private readonly Guid _orderId = Guid.NewGuid();
    private StreamId Stream => StreamId.ForAggregate<Order>(_tenant, _orderId);

    [Fact]
    public async Task A_foreign_customer_cannot_observe_the_rest_of_an_oversized_history()
    {
        var pages = new Pages(int.MaxValue, [Draft()]);
        var history = new OrderHistoryReader(new BoundedHistoryReader(pages));

        (await history.ReadAsync(_tenant, _orderId, Guid.NewGuid(), default)).Should().BeNull();
        pages.Requests.Should().Equal(new StreamVersionRange(1, 1));
    }

    [Fact]
    public async Task A_later_append_cannot_enter_the_captured_prefix_or_change_has_more()
    {
        var pages = new Pages(1, [Draft()]);
        var window = await new BoundedHistoryReader(pages).ReadAsync(Stream, 500, default);

        pages.Head.Should().Be(2);
        pages.Requests.Should().Equal(new StreamVersionRange(1, 1));
        window.Events.Should().ContainSingle();
        window.HasMore.Should().BeFalse();
    }

    [Fact]
    public async Task A_missing_row_or_unreadable_payload_is_incomplete_history()
    {
        var missing = new BoundedHistoryReader(new Pages(2, [Draft()]));
        var read = () => missing.ReadAsync(Stream, 500, default);
        await read.Should().ThrowAsync<EventStreamReadException>();

        var malformed = new BoundedHistoryReader(new Pages(1, [], new JsonException()));
        read = () => malformed.ReadAsync(Stream, 1, default);
        (await read.Should().ThrowAsync<EventStreamReadException>()).Which.InnerException.Should().BeOfType<JsonException>();
    }

    [Fact]
    public async Task Cancellation_and_transport_failures_retain_their_meaning()
    {
        var pages = new Pages(1, [], new TimeoutException());
        var reader = new BoundedHistoryReader(pages);
        var cancelled = () => reader.ReadAsync(Stream, 1, new CancellationToken(canceled: true));
        await cancelled.Should().ThrowAsync<OperationCanceledException>();
        pages.Requests.Should().BeEmpty();

        var read = () => reader.ReadAsync(Stream, 1, default);
        await read.Should().ThrowAsync<TimeoutException>();
    }

    private EventEnvelope Draft()
    {
        var now = DateTime.UnixEpoch;
        var metadata = new EventMetadata(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), "Orders", now, _tenant);
        return new EventEnvelope(Stream, 1, metadata.EventId, nameof(OrderDrafted), 2,
            new OrderDrafted(_orderId, Guid.NewGuid(), now, "Web"), metadata, now, 1);
    }

    private sealed class Pages(int head, IReadOnlyList<EventEnvelope> rows, Exception? failure = null)
        : IEventStreamPageReader
    {
        public List<StreamVersionRange> Requests { get; } = [];
        public int Head { get; private set; } = head;
        public Task<int> ReadHeadVersionAsync(StreamId stream, CancellationToken ct) => Task.FromResult(Head);

        public Task<IReadOnlyList<EventEnvelope>> ReadRangeAsync(
            StreamId stream, StreamVersionRange range, CancellationToken ct)
        {
            Requests.Add(range);
            if (Head < int.MaxValue) Head++;
            if (failure is not null) throw failure;
            return Task.FromResult(rows);
        }

        public Task<IReadOnlyList<EventHeader>> ReadHeadersAsync(
            StreamId stream, StreamVersionRange range, CancellationToken ct) => throw new NotSupportedException();
    }
}
