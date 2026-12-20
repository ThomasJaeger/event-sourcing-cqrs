extern alias AdminConsoleHost;
using System.Text.Json;
using AdminConsoleHost::EventSourcingCqrs.Hosts.AdminConsole.Browser;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using EventSourcingCqrs.Domain.Abstractions;
using EventSourcingCqrs.Domain.Sales;
using EventSourcingCqrs.Domain.Sales.Events;
using EventSourcingCqrs.Infrastructure.EventStore.Kurrent;
using EventSourcingCqrs.IntegrationTests.Commands;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EventSourcingCqrs.IntegrationTests.AdminConsole;

// ADRs 0047 and 0058. Exercise the actual KurrentDB reader through the inspector.
// The initial page needs only headers. Requesting JSON separately must hydrate
// the selected payload through the same schema used for aggregate replay.
// AdminConsoleProviderCompositionTests covers registration in the host.
public sealed class EventStoreBrowserOverKurrentTests : IAsyncLifetime
{
    private static readonly DateTime SeedTime = new(2026, 5, 14, 12, 0, 0, DateTimeKind.Utc);

    private readonly IContainer _kurrent = new ContainerBuilder("kurrentplatform/kurrentdb:26.0.2")
        .WithCommand("--insecure", "--mem-db")
        .WithPortBinding(2113, true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilContainerIsHealthy())
        .Build();

    public Task InitializeAsync() => _kurrent.StartAsync();

    public Task DisposeAsync() => _kurrent.DisposeAsync().AsTask();

    [Fact]
    public async Task The_browser_reads_back_an_appended_stream_from_a_kurrent_event_store()
    {
        var connectionString =
            $"esdb://{_kurrent.Hostname}:{_kurrent.GetMappedPublicPort(2113)}?tls=false";
        var services = new ServiceCollection();
        services.AddSingleton<IEventTypeProvider, SalesEventTypeProvider>();
        services.AddKurrentEventStore(opts => opts.ConnectionString = connectionString);
        await using var provider = services.BuildServiceProvider();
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
