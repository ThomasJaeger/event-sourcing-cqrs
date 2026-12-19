using EventSourcingCqrs.Application.Commands.Sales;
using EventSourcingCqrs.Application.Queries.Sales;
using EventSourcingCqrs.Domain.Billing.Events;
using EventSourcingCqrs.Domain.Sales;
using EventSourcingCqrs.Domain.SharedKernel;

namespace EventSourcingCqrs.Demo.Seeder.Scenarios;

// A saga that cannot proceed, and what the system does about it.
//
// The order here is ordinary. It is drafted, filled and placed exactly as the clean scenario's is,
// and nothing about it is malformed. What stops it is one line whose SKU has no inventory behind
// it. The fulfillment process manager resolves every line's SKU through a projection-private
// lookup before it reserves anything, and a SKU absent from that lookup resolves to nothing. There
// is no failure seam here and no injected fault: an unmapped SKU is ordinary data, and the
// scenario reaches the compensation path through the front door.
//
// What the compensation does, read from the process manager rather than assumed. The payment is
// authorized first, because authorization happens on OrderPlaced and the reservations come after
// it, so there is a real authorization to undo. The fan-out records the line as failed rather than
// reserved, and with no line reserved the compensation has nothing to release. It cancels the
// order before voiding the authorization, fencing further fulfillment first (ADR 0055).
//
// So the events this leaves behind are PaymentVoided on the payment's stream and OrderCancelled on
// the order's, plus the process manager's own transitions on its stream. No inventory event is
// written at all, which is why no inventory row moves and why the SKU stays absent from every read
// model. That is what makes a fresh SKU per run free here where it would not be in the clean
// scenario: nothing creates inventory for it, so nothing accumulates.
//
// Wait for this order's cancelled state and payment void in its detail timeline. A global feed
// head is not a workflow-completion condition: Sales projections stop at OrderCancelled while
// PaymentVoided advances that head, and catching up to OrderPlaced says nothing about compensation.
public static class CompensationScenario
{
    private const int Quantity = 3;
    private const decimal UnitPrice = 9.99m;

    private static readonly Address ShippingAddress =
        new("500 Terry Francine Street", "South San Francisco", "94080", "US");

    public static async Task RunAsync(SeederContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        var customerId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var lineId = Guid.NewGuid();

        // Unmapped by construction. Nothing in this scenario creates inventory, so no
        // InventoryCreated ever names this SKU and the lookup the process manager reads stays empty
        // for it however many times the seeder runs.
        var sku = $"UNMAPPED-{orderId.ToString("N")[..8].ToUpperInvariant()}";

        Console.WriteLine();
        Console.WriteLine("== Compensation: an order whose reservation cannot be made ==");
        Console.WriteLine($"  this run's order {orderId} for a fresh customer {customerId}.");
        Console.WriteLine($"  its one line carries {sku}, a SKU no inventory was ever created for.");
        Console.WriteLine(
            $"  the wait is bounded at {ScenarioWait.Budget.TotalSeconds:N0}s and polls every " +
            $"{ScenarioWait.PollInterval.TotalMilliseconds:N0}ms. A wait that ends on its bound fails the run.");

        Console.WriteLine();
        Console.WriteLine("  1. Drafting, filling and placing an ordinary order.");
        await context.Commands.SendAsync(new DraftOrder(orderId, customerId), ct);
        var price = new Money(UnitPrice, Currency.USD);
        await context.Commands.SendAsync(
            new AddOrderLine(orderId, lineId, sku, Quantity, price), ct);
        Console.WriteLine($"     line {sku} x{Quantity} at {price}.");
        await context.Commands.SendAsync(new SetOrderShippingAddress(orderId, ShippingAddress), ct);
        await context.Commands.SendAsync(new PlaceOrder(orderId), ct);
        Console.WriteLine("     order placed. Nothing about it is invalid and it will not be fulfilled.");

        Console.WriteLine();
        Console.WriteLine("  2. What the process manager does with it.");
        Console.WriteLine("     it authorizes payment first, because authorization happens on OrderPlaced.");
        Console.WriteLine("     then it resolves each line's SKU through the lookup projection, and finds nothing.");
        Console.WriteLine("     with no line reserved there is nothing to release, so it cancels and voids.");

        var view = await ScenarioWait.ForOrderAsync(
            orderId, customerId, nameof(PaymentVoided),
            token => context.Queries.AskAsync(new GetOrderDetail(orderId), token), ct, OrderStatus.Cancelled);
        NarrateFinalState(view);
    }

    private static void NarrateFinalState(OrderDetailView view)
    {
        Console.WriteLine();
        Console.WriteLine("  3. Final state, read back through the query bus.");
        Console.WriteLine($"     order {view.Header.OrderId} for customer {view.Header.CustomerId}.");
        Console.WriteLine($"     status {view.Header.Status}, total {view.Header.Total}.");
        Console.WriteLine(
            $"     placed {Stamp(view.Header.PlacedUtc)}, cancelled {Stamp(view.Header.CancelledUtc)}.");
        Console.WriteLine($"     timeline carries {view.Timeline.Count} events:");
        foreach (var row in view.Timeline)
        {
            Console.WriteLine($"       {row.GlobalPosition,6}  {row.EventType}");
        }

        Console.WriteLine(
            "     the payment was authorized and then voided, and no inventory event was written at all.");
    }

    private static string Stamp(DateTime? value)
        => value is null ? "never" : value.Value.ToString("u");
}
