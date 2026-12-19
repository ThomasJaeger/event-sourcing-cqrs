using EventSourcingCqrs.Infrastructure.EventStore.DynamoDb;
using FluentAssertions;
using Xunit;

namespace EventSourcingCqrs.Infrastructure.Tests.DynamoDb;

public sealed class DynamoDbShardDiscoveryTests
{
    [Fact]
    public async Task Discovery_checks_later_pages_for_the_enabled_stream_and_stops_when_it_finds_it()
    {
        var checkedArns = new List<string>();
        Task<DynamoDbStreamPage> List(string? after, CancellationToken ct)
            => Task.FromResult(after switch
            {
                null => new DynamoDbStreamPage(["disabled"], "next"),
                "next" => new DynamoDbStreamPage(["enabled", "unused"], "unneeded"),
                _ => throw new InvalidOperationException($"Unexpected continuation {after}."),
            });

        Task<bool> IsEnabled(string arn, CancellationToken ct)
        {
            checkedArns.Add(arn);
            return Task.FromResult(arn == "enabled");
        }

        var result = await DynamoDbStreamDiscovery.FindEnabledAsync(List, IsEnabled);

        result.Should().Be("enabled");
        checkedArns.Should().Equal("disabled", "enabled");
    }

    [Fact]
    public async Task Discovery_follows_every_continuation_even_when_a_page_is_empty()
    {
        // LocalStack cannot deterministically split a table into more than 100 shards.
        // This pins our page-walking policy through an owned internal delegate, not an
        // SDK stand-in. The existing live dispatch facts exercise the SDK mapping.
        var requested = new List<string?>();
        Task<DynamoDbStreamPage> ReadPage(string? after, CancellationToken ct)
        {
            requested.Add(after);
            return Task.FromResult(after switch
            {
                null => new DynamoDbStreamPage(["parent"], "page-one"),
                "page-one" => new DynamoDbStreamPage([], "page-two"),
                "page-two" => new DynamoDbStreamPage(["child-a", "child-b"], null),
                _ => throw new InvalidOperationException($"Unexpected continuation {after}."),
            });
        }

        var shards = new List<string>();
        await foreach (var shard in DynamoDbStreamDiscovery.ReadAllAsync(ReadPage))
            shards.Add(shard);

        shards.Should().Equal("parent", "child-a", "child-b");
        requested.Should().Equal(new string?[] { null, "page-one", "page-two" });
    }
}
