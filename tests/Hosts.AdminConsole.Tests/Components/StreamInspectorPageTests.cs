using System.Text.Json;
using EventSourcingCqrs.Domain.Abstractions;
using EventSourcingCqrs.Hosts.AdminConsole.Browser;
using FluentAssertions;
using Xunit;

namespace EventSourcingCqrs.Hosts.AdminConsole.Tests.Components;

public class StreamInspectorPageTests
{
    private const string Stream = "order:0f8fad5b07d04015b9d063e8e9e7d6f8";

    [Fact]
    public async Task Moving_back_and_forward_uses_one_capture_even_after_new_events_arrive()
    {
        var source = new Reader { Head = 19 };
        IStreamInspector inspector = new StreamInspector(source, new JsonSerializerOptions());
        var page = await inspector.InspectStreamAsync(Stream, default);
        page.Events.Select(e => e.StreamVersion).Should().Equal(17, 18, 19);
        page.SelectedVersion.Should().Be(19);

        source.Head = 25;
        var all = page.Events.ToList();
        while (page.Events[0].StreamVersion > 1)
        {
            var target = page.Events[0].StreamVersion - 1;
            page = await inspector.InspectStreamAsync(Stream, target.ToString(), page.UpperVersion, default);
            page.SelectedVersion.Should().Be(target);
            all.InsertRange(0, page.Events);
        }
        all.Select(e => e.StreamVersion).Should().Equal(Enumerable.Range(1, 19));
        var later = await inspector.InspectStreamAsync(Stream, "17", page.UpperVersion, default);
        later.Events.Select(e => e.StreamVersion).Should().Equal(17, 18, 19);
        source.HeadReads.Should().Be(1);
        source.Payloads.Should().BeEmpty();

        (await inspector.ReadPayloadAsync(Stream, 18, default)).Should().Contain("Version18");
        source.Payloads.Should().Equal(new StreamVersionRange(18, 18));
        var refreshed = await inspector.InspectStreamAsync(Stream, default);
        refreshed.UpperVersion.Should().Be(25);
        refreshed.Events.Should().ContainSingle().Which.StreamVersion.Should().Be(25);
    }

    [Theory]
    [InlineData("0", true)]
    [InlineData("bad", true)]
    [InlineData("2147483648", true)]
    [InlineData("2147483647", false)]
    public async Task Captures_at_the_version_limit_cannot_overflow_or_load_unrequested_payloads(string target, bool missing)
    {
        var source = new Reader { Head = int.MaxValue };
        IStreamInspector inspector = new StreamInspector(source, new JsonSerializerOptions());
        var page = await inspector.InspectStreamAsync(Stream, target, null, default);
        page.SelectedVersion.Should().Be(int.MaxValue);
        page.MissingVersion.Should().Be(missing);
        page.Events.Count.Should().Be(7);
        (await inspector.ReadOrderChangeAsync(Stream, int.MaxValue, default)).Should().BeNull();
        source.Payloads.Should().BeEmpty();
    }

    [Fact]
    public async Task A_missing_version_is_reported_instead_of_showing_a_neighbor_as_the_selection()
    {
        IStreamInspector inspector = new StreamInspector(new Reader { Head = 5, Incomplete = true }, new JsonSerializerOptions());
        var read = () => inspector.InspectStreamAsync(Stream, default);
        await read.Should().ThrowAsync<InvalidOperationException>();
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(3, 2)]
    [InlineData(1, 501)]
    public void Invalid_or_unbounded_ranges_are_refused(int first, int last)
    {
        var create = () => new StreamVersionRange(first, last);
        create.Should().Throw<ArgumentOutOfRangeException>();
    }

    private sealed record ExampleEvent(string Name) : IDomainEvent;

    private sealed class Reader : IEventStreamPageReader
    {
        public int Head { get; set; }
        public bool Incomplete { get; init; }
        public int HeadReads { get; private set; }
        public List<StreamVersionRange> Payloads { get; } = [];
        private static readonly EventMetadata Metadata = new(Guid.NewGuid(), Guid.Empty, Guid.Empty,
            Guid.Empty, "test", DateTime.UtcNow, WellKnownTenants.Default);

        public Task<int> ReadHeadVersionAsync(StreamId stream, CancellationToken ct)
        {
            HeadReads++;
            return Task.FromResult(Head);
        }

        public Task<IReadOnlyList<EventHeader>> ReadHeadersAsync(StreamId stream, StreamVersionRange range, CancellationToken ct)
        {
            range.Count.Should().BeLessThanOrEqualTo(8);
            return Task.FromResult<IReadOnlyList<EventHeader>>(Enumerable.Range(range.First, range.Count)
                .Skip(Incomplete ? 1 : 0).Select(v => new EventHeader(v, "ExampleEvent", 1,
                    Metadata.OccurredUtc, v, Metadata)).ToArray());
        }

        public Task<IReadOnlyList<EventEnvelope>> ReadRangeAsync(StreamId stream, StreamVersionRange range, CancellationToken ct)
        {
            Payloads.Add(range);
            return Task.FromResult<IReadOnlyList<EventEnvelope>>([new EventEnvelope(
                stream, range.First, Metadata.EventId, "ExampleEvent", 1, new ExampleEvent($"Version{range.First}"),
                Metadata, Metadata.OccurredUtc, range.First)]);
        }
    }
}
