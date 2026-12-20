extern alias AdminConsoleHost;
extern alias WorkersHost;

using System.Text.Json;
using EventSourcingCqrs.Application;
using EventSourcingCqrs.Domain.Abstractions;
using EventSourcingCqrs.Domain.Sales.Events;
using EventSourcingCqrs.Infrastructure.Versioning;
using EventSourcingCqrs.IntegrationTests.AdminConsole;
using EventSourcingCqrs.IntegrationTests.Authentication;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using WorkersHost::EventSourcingCqrs.Hosts.Workers;
using WorkerProvider = WorkersHost::EventSourcingCqrs.Hosts.Workers.EventStoreProvider;
using Xunit;

namespace EventSourcingCqrs.IntegrationTests.Parity;

public sealed class AggregateEventSchemaTests
{
    private const string Connection = "Host=localhost;Database=unused;Username=u;Password=p";

    [Fact]
    public void All_hosts_resolve_the_same_storage_names_versions_and_historical_fixtures()
    {
        using var api = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            Configure(b).UseSetting("FORWARDED_IDENTITY_SIGNING_SECRET", ForwardedIdentityTestHeader.SigningSecret));
        using var admin = new WebApplicationFactory<AdminConsoleHost::Program>().WithWebHostBuilder(b =>
            Configure(b).WithOperatorCredentials());
        using var workers = WorkersHostFactory.Build(WorkerProvider.Postgres, Connection, Connection);

        var expected = Schema(api.Services);
        Schema(admin.Services).Should().Equal(expected);
        Schema(workers.Services).Should().Equal(expected);
    }

    [Fact]
    public void Adding_the_same_schema_twice_preserves_one_registration_per_type_and_no_process_managers()
    {
        using var services = new ServiceCollection()
            .AddSalesEventSchema().AddAggregateEventSchema().AddAggregateEventSchema().BuildServiceProvider();
        services.GetServices<IEventTypeProvider>().Should().HaveCount(4);
        services.GetServices<IEventUpcaster>().Should().ContainSingle().Which.Should().BeOfType<OrderDraftedV1ToV2>();
        services.GetServices<IProcessManagerEventTypeProvider>().Should().BeEmpty();
    }

    private static IWebHostBuilder Configure(IWebHostBuilder builder) => builder
        .UseSetting("EVENT_STORE_PROVIDER", "Postgres")
        .UseSetting("EVENT_STORE_CONNECTION_STRING", Connection)
        .UseSetting("READ_MODEL_CONNECTION_STRING", Connection);

    private static (Type Type, string Name, int Version)[] Schema(IServiceProvider services)
    {
        var pipeline = services.GetRequiredService<EventUpcasterPipeline>();
        var types = services.GetServices<IEventTypeProvider>().SelectMany(p => p.GetEventTypes()).ToArray();
        types.Should().HaveCount(22).And.OnlyHaveUniqueItems();
        types.Should().NotIntersectWith(services.GetServices<IProcessManagerEventTypeProvider>()
            .SelectMany(p => p.GetEventTypes()));
        var options = services.GetRequiredService<JsonSerializerOptions>();
        CheckDraft(pipeline, options, 1, "", OrderDrafted.UnknownChannel);
        CheckDraft(pipeline, options, 1, ",\"channel\":\"legacy\"", "legacy");
        CheckDraft(pipeline, options, 2, ",\"channel\":\"partner\"", "partner");
        return types.Select(type =>
        {
            var name = pipeline.StorageNameFor(type);
            var version = pipeline.CurrentVersionFor(name);
            pipeline.ResolveType(name, version).Should().Be(type);
            return (type, name, version);
        }).OrderBy(t => t.name, StringComparer.Ordinal).ToArray();
    }

    private static void CheckDraft(
        EventUpcasterPipeline pipeline, JsonSerializerOptions options, int version, string channelJson, string expected)
    {
        const string name = "OrderDrafted";
        pipeline.CurrentVersionFor(name).Should().Be(2);
        var fixture = $$"""
            {"order_id":"01234567-89ab-cdef-0123-456789abcdef",
             "customer_id":"11111111-2222-3333-4444-555555555555",
             "drafted_utc":"2026-05-12T12:00:00Z"{{channelJson}}}
            """;
        var stored = JsonSerializer.Deserialize(fixture, pipeline.ResolveType(name, version), options);
        pipeline.Upcast(name, version, stored!).Should().Be(new OrderDrafted(
            Guid.Parse("01234567-89ab-cdef-0123-456789abcdef"),
            Guid.Parse("11111111-2222-3333-4444-555555555555"),
            new DateTime(2026, 5, 12, 12, 0, 0, DateTimeKind.Utc), expected));
    }
}
