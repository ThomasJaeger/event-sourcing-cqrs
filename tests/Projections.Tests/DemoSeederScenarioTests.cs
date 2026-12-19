using System.Data.Common;
using System.Text.Json;
using EventSourcingCqrs.Application.Commands.Fulfillment;
using EventSourcingCqrs.Application.Commands.Sales;
using EventSourcingCqrs.Application.Queries.Fulfillment;
using EventSourcingCqrs.Application.Queries.Sales;
using EventSourcingCqrs.Demo.Seeder;
using EventSourcingCqrs.Demo.Seeder.Scenarios;
using EventSourcingCqrs.Domain.Abstractions;
using EventSourcingCqrs.Domain.Billing.Events;
using EventSourcingCqrs.Domain.Fulfillment.Events;
using EventSourcingCqrs.Domain.Fulfillment.ReadModels;
using EventSourcingCqrs.Domain.Sales;
using EventSourcingCqrs.Domain.Sales.Events;
using EventSourcingCqrs.Domain.Sales.ReadModels;
using EventSourcingCqrs.Domain.SharedKernel;
using EventSourcingCqrs.Projections.Infrastructure;
using EventSourcingCqrs.Projections.OrderThroughput;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EventSourcingCqrs.Projections.Tests;

public sealed class DemoSeederScenarioTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Clean_order_observes_its_shipment_and_completion_even_when_the_feed_is_caught_up(
        bool delayShipment, bool delayCompletion)
    {
        using var provider = CreateProjectionProvider();
        var bus = new FulfillmentBus(delayShipment, delayCompletion);
        var context = CreateContext(provider, bus);

        await CleanOrderScenario.RunAsync(context, default);

        bus.ScheduledTenants.Should().ContainSingle();
        bus.Completed.Should().BeTrue();
    }

    [Fact]
    public async Task Both_tenants_must_see_their_own_scheduled_shipment()
    {
        using var provider = CreateProjectionProvider();
        var bus = new FulfillmentBus(delayShipment: true);

        await TenantsScenario.RunAsync(CreateContext(provider, bus), default);

        bus.ScheduledTenants.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_customer_mismatch_aborts_the_tenant_demonstration()
    {
        using var provider = CreateProjectionProvider();
        var bus = new FulfillmentBus(wrongCustomer: true);

        Func<Task> run = () => TenantsScenario.RunAsync(CreateContext(provider, bus), default);

        await run.Should().ThrowAsync<InvalidOperationException>().WithMessage("*customer*");
    }

    private static SeederContext CreateContext(ServiceProvider provider, FulfillmentBus bus)
        => new(bus, bus, new ProjectionCatchUpWaiter(
            new FixedHead(10), new FixedCheckpoint(10), provider, TimeProvider.System), new JsonSerializerOptions());

    [Fact]
    public async Task Completed_compensation_succeeds_when_payment_void_is_after_the_sales_checkpoint()
    {
        var commands = new RecordingCommands();
        var queries = new CompensationQueries(commands, incompleteReads: 0);
        using var provider = CreateProjectionProvider();
        var waiter = new ProjectionCatchUpWaiter(
            new FixedHead(11), new FixedCheckpoint(10), provider, new ExpiringTimeProvider());
        var context = new SeederContext(commands, queries, waiter, new JsonSerializerOptions());

        await CompensationScenario.RunAsync(context, CancellationToken.None);

        queries.CompletedReads.Should().BePositive();
    }

    [Fact]
    public async Task A_cancelled_order_without_its_payment_void_does_not_finish_the_scenario()
    {
        var commands = new RecordingCommands();
        var queries = new CompensationQueries(commands, incompleteReads: 1);
        using var provider = CreateProjectionProvider();
        var waiter = new ProjectionCatchUpWaiter(
            new FixedHead(10), new FixedCheckpoint(10), provider, TimeProvider.System);
        var context = new SeederContext(commands, queries, waiter, new JsonSerializerOptions());

        await CompensationScenario.RunAsync(context, CancellationToken.None);

        queries.CompletedReads.Should().BePositive("the scenario must observe this order's payment void before reporting completion");
    }

    private static ServiceProvider CreateProjectionProvider()
        => new ServiceCollection()
            .AddSingleton<IEventHandler<OrderCancelled>>(
                new OrderThroughputProjection(new InMemoryOrderThroughputStore()))
            .BuildServiceProvider();

    private sealed class RecordingCommands : ICommandBus
    {
        public Guid OrderId { get; private set; }
        public Guid CustomerId { get; private set; }

        public Task SendAsync(ICommand command, CancellationToken ct)
        {
            if (command is DraftOrder drafted)
            {
                OrderId = drafted.OrderId;
                CustomerId = drafted.CustomerId;
            }
            return Task.CompletedTask;
        }

        public Task SendAsync(ICommand command, string? key, CancellationToken ct) => SendAsync(command, ct);
        public Task SendAsync(ICommand command, Guid actor, IReadOnlyCollection<Role> roles,
            TenantId tenant, string? key, CancellationToken ct) => SendAsync(command, ct);
    }

    private sealed class CompensationQueries(RecordingCommands commands, int incompleteReads) : IQueryBus
    {
        private int _reads;
        public int CompletedReads { get; private set; }

        public Task<TResult> AskAsync<TResult>(IQuery<TResult> query, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var detail = (GetOrderDetail)(object)query;
            detail.OrderId.Should().Be(commands.OrderId);
            var complete = _reads++ >= incompleteReads;
            if (complete) CompletedReads++;
            var now = DateTime.UtcNow;
            var header = new OrderDetailRow(commands.OrderId, commands.CustomerId, OrderStatus.Cancelled,
                now, null, now, null, null, null, null, now);
            var cancelled = new OrderDetailTimelineRow(commands.OrderId, 10, nameof(OrderCancelled), now, "{}");
            var voided = new OrderDetailTimelineRow(commands.OrderId, 11, nameof(PaymentVoided), now, "{}");
            var view = new OrderDetailView(header, [], complete ? [cancelled, voided] : [cancelled]);
            return Task.FromResult((TResult)(object)view);
        }

        public Task<TResult> AskAsync<TResult>(IQuery<TResult> query, Guid actor,
            IReadOnlyCollection<Role> roles, TenantId tenant, CancellationToken ct) => AskAsync(query, ct);
    }

    // Commands return before the process manager produces its next event. Expose that
    // intermediate view once per tenant, with the same order ID under both tenants.
    private sealed class FulfillmentBus(bool delayShipment = false, bool delayCompletion = false,
        bool wrongCustomer = false) : ICommandBus, IQueryBus
    {
        private readonly Dictionary<TenantId, DraftOrder> _orders = [];
        private readonly HashSet<TenantId> _queried = [];
        private readonly Guid _shipment = Guid.NewGuid();
        private bool _delivered;
        private int _completionReads;
        public HashSet<TenantId> ScheduledTenants { get; } = [];
        public bool Completed { get; private set; }

        public Task SendAsync(ICommand command, CancellationToken ct)
            => SendAsync(command, null, ct);

        public Task SendAsync(ICommand command, string? key, CancellationToken ct)
            => SendAsync(command, Guid.Empty, [], WellKnownTenants.Default, key, ct);

        public Task SendAsync(ICommand command, Guid actor, IReadOnlyCollection<Role> roles,
            TenantId tenant, string? key, CancellationToken ct)
        {
            switch (command)
            {
                case DraftOrder drafted: _orders.Add(tenant, drafted); break;
                case DispatchShipment dispatch: dispatch.ShipmentId.Should().Be(_shipment); break;
                case DeliverShipment: _delivered = true; break;
            }
            return Task.CompletedTask;
        }

        public Task<TResult> AskAsync<TResult>(IQuery<TResult> query, CancellationToken ct)
            => AskAsync(query, Guid.Empty, [], WellKnownTenants.Default, ct);

        public Task<TResult> AskAsync<TResult>(IQuery<TResult> query, Guid actor,
            IReadOnlyCollection<Role> roles, TenantId tenant, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            object? result = (object)query switch
            {
                GetInventoryDashboardBySku => null,
                GetAllInventoryDashboard => Array.Empty<InventoryDashboardRow>(),
                ListOrders => Array.Empty<OrderListRow>(),
                GetOrderDetail detail => ReadDetail(tenant, detail.OrderId),
                _ => throw new NotSupportedException(query.GetType().Name),
            };
            return Task.FromResult((TResult)result!);
        }

        private OrderDetailView ReadDetail(TenantId tenant, Guid orderId)
        {
            var order = _orders[tenant];
            orderId.Should().Be(order.OrderId);
            var now = DateTime.UtcNow;
            var timeline = new List<OrderDetailTimelineRow>();
            if (!delayShipment || !_queried.Add(tenant))
            {
                ScheduledTenants.Add(tenant);
                var scheduled = new ShipmentScheduled(_shipment, orderId, new Address("1 Main", "City", "123", "US"), [], now);
                timeline.Add(new(orderId, 11, nameof(ShipmentScheduled), now, JsonSerializer.Serialize(scheduled)));
            }
            Completed = _delivered && (!delayCompletion || _completionReads++ > 0);
            if (Completed) timeline.Add(new(orderId, 12, nameof(OrderCompleted), now, "{}"));
            var customer = wrongCustomer ? Guid.NewGuid() : order.CustomerId;
            var header = new OrderDetailRow(orderId, customer, Completed ? OrderStatus.Completed : OrderStatus.Placed,
                now, null, null, Completed ? now : null, null, null, null, now);
            return new OrderDetailView(header, [], timeline);
        }
    }

    private sealed class FixedHead(long position) : IProjectionFeedHeadPosition
    {
        public Task<long> GetFeedHeadPositionAsync(CancellationToken ct) => Task.FromResult(position);
    }

    private sealed class FixedCheckpoint(long position) : ICheckpointStore
    {
        public Task<long> GetPositionAsync(string name, CancellationToken ct) => Task.FromResult(position);
        public Task<long> GetPositionAsync(string name, DbTransaction transaction, CancellationToken ct) => throw new NotSupportedException();
        public Task AdvanceAsync(string name, long value, DbTransaction transaction, CancellationToken ct) => throw new NotSupportedException();
        public Task AdvanceAsync(string name, long value, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class ExpiringTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow()
        {
            var result = _now;
            _now = _now.AddMinutes(1);
            return result;
        }
    }
}
