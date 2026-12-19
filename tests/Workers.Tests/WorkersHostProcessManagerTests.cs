using EventSourcingCqrs.Application.Commands.Fulfillment;
using EventSourcingCqrs.Application.Commands.Sales;
using EventSourcingCqrs.Application.Queries.Fulfillment;
using EventSourcingCqrs.Application.Queries.Sales;
using EventSourcingCqrs.Domain.Abstractions;
using EventSourcingCqrs.Domain.Billing;
using EventSourcingCqrs.Domain.Billing.Events;
using EventSourcingCqrs.Domain.Fulfillment;
using EventSourcingCqrs.Domain.Fulfillment.Events;
using EventSourcingCqrs.Domain.Sales;
using EventSourcingCqrs.Domain.Sales.Events;
using EventSourcingCqrs.Domain.SharedKernel;
using EventSourcingCqrs.Hosts.Workers;
using EventSourcingCqrs.ProcessManagers.OrderFulfillment;
using EventSourcingCqrs.ProcessManagers.Returns;
using EventSourcingCqrs.TestInfrastructure;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace EventSourcingCqrs.Workers.Tests;

// End-to-end through the Workers host: the outbox dispatcher's new
// IProcessManagerHandler<T> routing (commit 27, scope-per-message) drives both
// process managers through the real pipeline. The harness tests short-circuit the
// pipeline; these exercise the registered handlers, the scope-per-message
// resolution of scoped PM handlers and their scoped repositories, and the
// command/event/outbox cascade end-to-end. Event timestamps are now-based so the
// AwaitingPayment timeout (fire-at = OccurredUtc + the configured window) stays in
// the future and does not race the cascade.
public class WorkersHostProcessManagerTests : IClassFixture<PostgresFixture>
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan PollBudget = TimeSpan.FromSeconds(20);

    private readonly PostgresFixture _fixture;

    public WorkersHostProcessManagerTests(PostgresFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task A_retried_ten_line_order_reserves_and_releases_each_line_once_on_one_inventory_stream()
    {
        var connStr = await _fixture.CreateMigratedDatabaseAsync();
        using var host = WorkersHostFactory.Build(EventStoreProvider.Postgres, connStr, connStr);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        await host.StartAsync(ct);
        try
        {
            var commands = host.Services.GetRequiredService<ICommandBus>();
            var queries = host.Services.GetRequiredService<IQueryBus>();
            var store = host.Services.GetRequiredService<IEventStore>();
            var actor = Guid.NewGuid();
            var tenant = WellKnownTenants.Default;
            var orderId = Guid.NewGuid();
            var inventoryId = Guid.NewGuid();
            const string sku = "NOTEBOOK";
            var lines = Enumerable.Range(0, 10).Select(_ => Guid.NewGuid()).ToArray();

            Task Send(ICommand command, string key)
                => commands.SendAsync(command, actor, [Role.Admin], tenant, key, ct);
            Task<IReadOnlyList<EventEnvelope>> History<T>(Guid id) where T : AggregateRoot
                => store.ReadStreamAsync(StreamId.ForAggregate<T>(tenant, id), 0, ct);
            Task<OrderFulfillmentProcessManager?> Workflow()
                => LoadPmAsync<OrderFulfillmentProcessManager>(
                    host, StreamPrefixes.OrderFulfillmentPm, orderId, sid => new(sid), ct);
            async Task ExpectInventory(int reserved)
            {
                var row = await PollAsync(
                    () => queries.AskAsync(new GetInventoryDashboardBySku(sku), actor, [Role.Admin], tenant, ct),
                    item => item.OnHandQuantity == 25 && item.ReservedQuantity == reserved, ct);
                row.Should().NotBeNull($"the dashboard should show 25 on hand and {reserved} reserved");
            }

            await Send(new CreateInventory(inventoryId, sku), "create");
            var stock = new AdjustInventory(inventoryId, 20, "Opening stock");
            await Send(stock, "stock-東京");
            await Send(stock, "stock-東京");
            await Send(new AdjustInventory(inventoryId, 5, "Resupply"), "stock-京都");
            await ExpectInventory(0);

            await Send(new DraftOrder(orderId, actor), "draft");
            foreach (var lineId in lines)
            {
                var add = new AddOrderLine(orderId, lineId, sku, 1, new Money(1.15m, Currency.USD));
                await Send(add, lineId.ToString("N"));
                await Send(add, lineId.ToString("N"));
            }
            await Send(new SetOrderShippingAddress(orderId, Address()), "address");
            await Send(new PlaceOrder(orderId), "place");
            await Send(new PlaceOrder(orderId), "place");

            var placed = await PollAsync(Workflow, pm => pm.State == OrderFulfillmentState.AwaitingDispatch, ct);
            placed.Should().NotBeNull();
            await ExpectInventory(lines.Length);
            var detail = new GetOrderDetail(orderId);
            var visible = await PollAsync(
                () => queries.AskAsync(detail, actor, [Role.Admin], tenant, ct),
                view => view.Timeline.Any(row => row.EventType == nameof(ShipmentScheduled)), ct);
            visible.Should().NotBeNull();
            var otherTenant = TenantId.From(Guid.NewGuid());
            (await queries.AskAsync(detail, actor, [Role.Admin], otherTenant, ct)).Should().BeNull();

            var shipment = await History<Shipment>(placed!.ShipmentId);
            shipment.Select(e => e.Payload).OfType<ShipmentScheduled>().Should().ContainSingle()
                .Which.Lines.Select(line => line.LineId).Should().BeEquivalentTo(lines);

            var cancellation = new CancelOrder(orderId, "Cancel before dispatch", actor);
            await Send(cancellation, "cancel");
            await Send(cancellation, "cancel");
            (await PollAsync(Workflow, pm => pm.State == OrderFulfillmentState.Cancelled, ct)).Should().NotBeNull();
            await ExpectInventory(0);

            var inventory = (await History<Inventory>(inventoryId)).Select(e => e.Payload).ToList();
            inventory.OfType<InventoryReserved>().Select(e => e.LineId).Should().BeEquivalentTo(lines);
            inventory.OfType<InventoryReleased>().Select(e => e.LineId).Should().BeEquivalentTo(lines);
            var payment = (await History<Payment>(placed.PaymentId)).Select(e => e.Payload).ToList();
            payment.OfType<PaymentAuthorized>().Should().ContainSingle().Which.Amount.Amount.Should().Be(11.50m);
            payment.OfType<PaymentVoided>().Should().ContainSingle();
            (await History<Order>(orderId)).Count(e => e.Payload is OrderCancelled).Should().Be(1);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task OrderFulfillment_PM_compensates_an_uninventoried_order_to_cancelled()
    {
        var connStr = await _fixture.CreateMigratedDatabaseAsync();
        using var host = WorkersHostFactory.Build(EventStoreProvider.Postgres, connStr, connStr);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await host.StartAsync(cts.Token);
        try
        {
            var now = DateTime.UtcNow;
            var orderId = Guid.NewGuid();
            var customerId = Guid.NewGuid();
            var lineId = Guid.NewGuid();
            var stream = StreamId.ForAggregate<Order>(WellKnownTenants.Default, orderId);

            // No inventory exists for SKU-1, so the OF PM authorizes payment, fails
            // to reserve, then voids and cancels end-to-end through the real
            // dispatcher routing and command pipeline.
            var seed = new HostEventSeed(host.Services, now, "integration-test");
            await seed.AppendAsync(stream,
            [
                new OrderDrafted(orderId, customerId, now, "web"),
                new OrderLineAdded(orderId, lineId, "SKU-1", 2, new Money(10m, Currency.USD), now),
                new ShippingAddressSet(orderId, Address(), now),
                new OrderPlaced(orderId, customerId, new Money(20m, Currency.USD), now),
            ], ct: cts.Token);

            var pm = await PollAsync(
                () => LoadPmAsync<OrderFulfillmentProcessManager>(
                    host, StreamPrefixes.OrderFulfillmentPm, orderId, sid => new(sid), cts.Token),
                p => p.State == OrderFulfillmentState.Cancelled,
                cts.Token);

            pm.Should().NotBeNull(
                "the OrderFulfillment PM should authorize, fail to reserve, void, and cancel end-to-end");
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Return_PM_goes_stuck_when_a_returned_sku_has_no_inventory_mapping()
    {
        var connStr = await _fixture.CreateMigratedDatabaseAsync();
        using var host = WorkersHostFactory.Build(EventStoreProvider.Postgres, connStr, connStr);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await host.StartAsync(cts.Token);
        try
        {
            var now = DateTime.UtcNow;
            var orderId = Guid.NewGuid();
            var shipmentId = Guid.NewGuid();
            var lines = new List<ShipmentLine> { new(orderId, Guid.NewGuid(), "SKU-UNMAPPED", 1) };
            var stream = StreamId.ForAggregate<Shipment>(WellKnownTenants.Default, shipmentId);

            // No SKU-to-inventory mapping exists, so the Return PM loads the
            // shipment, fails the lookup, and goes Stuck end-to-end.
            var seed = new HostEventSeed(host.Services, now, "integration-test");
            await seed.AppendAsync(stream,
            [
                new ShipmentScheduled(shipmentId, orderId, Address(), lines, now),
                new ShipmentReturned(shipmentId, "Customer return", now),
            ], ct: cts.Token);

            var pm = await PollAsync(
                () => LoadPmAsync<ReturnProcessManager>(
                    host, StreamPrefixes.ReturnPm, orderId, sid => new(sid), cts.Token),
                p => p.State == ReturnState.Stuck,
                cts.Token);

            pm.Should().NotBeNull(
                "the Return PM should load the shipment, fail the SKU lookup, and go Stuck end-to-end");
            pm!.StuckReason.Should().Contain("no inventory mapping");
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    // Pins the metadata the OrderFulfillment PM writes on the outbox route. ADR 0013 promises PM
    // rows join the aggregate trace by correlation_id; that only holds if the PM's own events carry
    // the causing workflow's identity. OrderPlaced opens the workflow (the handler's
    // HandleAsync(EventContext<OrderPlaced>) overload), so it is the causing event for the PM's
    // first save, and every event the PM writes belongs to that event's correlation.
    [Fact]
    public async Task OrderFulfillment_PM_events_carry_the_causing_workflow_identity_on_the_outbox_route()
    {
        var connStr = await _fixture.CreateMigratedDatabaseAsync();
        using var host = WorkersHostFactory.Build(EventStoreProvider.Postgres, connStr, connStr);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await host.StartAsync(cts.Token);
        try
        {
            var now = DateTime.UtcNow;
            var orderId = Guid.NewGuid();
            var customerId = Guid.NewGuid();
            var lineId = Guid.NewGuid();
            var correlationId = Guid.NewGuid();
            var stream = StreamId.ForAggregate<Order>(WellKnownTenants.Default, orderId);

            // The same uninventoried-SKU arc, seeded under one chosen correlation id so the PM's
            // metadata has something to be asserted against. OrderPlaced is held so its EventId can
            // be compared to the causation the PM's first event should carry.
            var eventStore = host.Services.GetRequiredService<IEventStore>();
            var seed = new HostEventSeed(host.Services, now, "integration-test");
            var orderPlaced = await seed.AppendAsync(stream,
            [
                new OrderDrafted(orderId, customerId, now, "web"),
                new OrderLineAdded(orderId, lineId, "SKU-1", 2, new Money(10m, Currency.USD), now),
                new ShippingAddressSet(orderId, Address(), now),
                new OrderPlaced(orderId, customerId, new Money(20m, Currency.USD), now),
            ], correlationId: correlationId, ct: cts.Token);

            await PollAsync(
                () => LoadPmAsync<OrderFulfillmentProcessManager>(
                    host, StreamPrefixes.OrderFulfillmentPm, orderId, sid => new(sid), cts.Token),
                p => p.State == OrderFulfillmentState.Cancelled,
                cts.Token);

            // Read the PM stream through IEventStore: IProcessManagerRepository rehydrates payloads
            // and discards the metadata this test is about.
            var pmStream = StreamId.ForProcessManager(
                StreamPrefixes.OrderFulfillmentPm, WellKnownTenants.Default, orderId);
            var pmEvents = await eventStore.ReadProcessManagerStreamAsync(pmStream, fromVersion: 0, cts.Token);

            pmEvents.Should().NotBeEmpty("the PM should have written its arc through the outbox route");

            var first = pmEvents[0].Metadata;
            first.CorrelationId.Should().Be(
                correlationId, "the PM's first event belongs to the workflow OrderPlaced started");
            first.CausationId.Should().Be(
                orderPlaced.EventId, "the PM's first event is caused by the OrderPlaced that triggered it");
            first.ActorId.Should().Be(SystemActors.OrderFulfillment.Id);
            first.Source.Should().Be(SystemActors.OrderFulfillment.ServiceName);

            pmEvents.Should().AllSatisfy(e =>
            {
                e.Metadata.CorrelationId.Should().Be(correlationId, "the whole PM arc is one workflow");
                e.Metadata.CausationId.Should().NotBe(Guid.Empty, "every PM event is caused by something");
                e.Metadata.ActorId.Should().Be(SystemActors.OrderFulfillment.Id);
                e.Metadata.Source.Should().Be(SystemActors.OrderFulfillment.ServiceName);
            });

            // Within one save batch, every event after the first is caused by the prior event's
            // EventId (EventMetadata.ForCausedEvent). The cancellation branch emits its events in a
            // single batch, so the PM's last event chains off its predecessor.
            pmEvents[^1].Metadata.CausationId.Should().Be(
                pmEvents[^2].Metadata.EventId,
                "events after the first in one save batch chain off the prior event");
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    private static async Task<TPm?> LoadPmAsync<TPm>(
        IHost host, string prefix, Guid orderId, Func<StreamId, TPm> factory, CancellationToken ct)
        where TPm : ProcessManager
    {
        await using var scope = host.Services.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<IProcessManagerRepository<TPm>>();
        return await repo.LoadAsync(StreamId.ForProcessManager(prefix, WellKnownTenants.Default, orderId), factory, ct);
    }

    private static async Task<TPm?> PollAsync<TPm>(
        Func<Task<TPm?>> load, Func<TPm, bool> done, CancellationToken ct)
        where TPm : class
    {
        var deadline = DateTime.UtcNow + PollBudget;
        while (DateTime.UtcNow < deadline)
        {
            var pm = await load();
            if (pm is not null && done(pm)) return pm;
            await Task.Delay(PollInterval, ct);
        }
        var last = await load();
        return last is not null && done(last) ? last : null;
    }

    private static Address Address() => new("1 Main St", "Smalltown", "12345", "US");
}
