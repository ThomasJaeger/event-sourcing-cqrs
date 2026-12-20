extern alias AdminConsoleHost;
using System.Text.Json;
using AdminConsoleHost::EventSourcingCqrs.Hosts.AdminConsole.Browser;
using DotNet.Testcontainers.Containers;
using EventSourcingCqrs.Domain.Abstractions;
using EventSourcingCqrs.Domain.Sales;
using EventSourcingCqrs.Domain.Sales.Events;
using EventSourcingCqrs.Infrastructure.EventStore.DynamoDb;
using EventSourcingCqrs.IntegrationTests.Commands;
using EventSourcingCqrs.TestInfrastructure;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EventSourcingCqrs.IntegrationTests.AdminConsole;

// ADRs 0049 and 0058. Exercise the actual DynamoDB reader through the inspector.
// The initial page needs only headers. Requesting JSON separately must hydrate
// the selected payload through the same schema used for aggregate replay.
// AdminConsoleProviderCompositionTests covers registration in the host.
public sealed class EventStoreBrowserOverDynamoDbTests : IAsyncLifetime
{
    private static readonly DateTime SeedTime = new(2026, 5, 14, 12, 0, 0, DateTimeKind.Utc);

    private readonly IContainer _localStack = LocalStackContainer.Create();

    public Task InitializeAsync() => _localStack.StartAsync();

    public Task DisposeAsync() => _localStack.DisposeAsync().AsTask();

    [Fact]
    public async Task The_browser_reads_back_an_appended_stream_from_a_dynamodb_event_store()
    {
        var serviceUrl = LocalStackContainer.ServiceUrl(_localStack);
        var services = new ServiceCollection();
        services.AddSingleton<IEventTypeProvider, SalesEventTypeProvider>();
        services.AddDynamoDbEventStore(opts =>
        {
            opts.ServiceUrl = serviceUrl;
            opts.AccessKeyId = "test";
            opts.SecretAccessKey = "test";
        });
        await using var provider = services.BuildServiceProvider();

        // The table is the schema, and this host runs no provisioner, so the fact provisions it the
        // way the relational fixtures migrate before handing a database over.
        await provider.GetRequiredService<DynamoDbTableProvisioner>()
            .EnsureTableAsync(CancellationToken.None);

        var eventStore = provider.GetRequiredService<IEventStore>();
        IStreamInspector inspector = new StreamInspector(
            provider.GetRequiredService<IEventStreamPageReader>(), provider.GetRequiredService<JsonSerializerOptions>());

        var orderId = Guid.NewGuid();
        var stream = StreamId.ForAggregate<Order>(WellKnownTenants.Default, orderId);
        await EventStoreSeed.AppendAsync(
            eventStore,
            stream,
            [new OrderDrafted(orderId, Guid.NewGuid(), SeedTime, "web")],
            CancellationToken.None);

        var result = await inspector.InspectStreamAsync(stream.Value, CancellationToken.None);

        result.Outcome.Should().Be(StreamInspectionOutcome.Found);
        result.Events.Should().ContainSingle();
        result.Events[0].EventType.Should().Be(nameof(OrderDrafted));
        (await inspector.ReadPayloadAsync(stream.Value, 1, default)).Should().Contain(orderId.ToString());
    }
}
