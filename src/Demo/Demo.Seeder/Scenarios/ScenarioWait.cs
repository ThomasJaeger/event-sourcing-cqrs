using EventSourcingCqrs.Application.Queries.Sales;
using EventSourcingCqrs.Domain.Fulfillment.Events;
using EventSourcingCqrs.Domain.Sales;

namespace EventSourcingCqrs.Demo.Seeder.Scenarios;

internal static class ScenarioWait
{
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    // Stock adjustments are already committed when the command returns. In the
    // isolated demo they are the last writes before the order is placed.
    public static async Task ForInventoryAsync(SeederContext context, CancellationToken ct)
    {
        Console.WriteLine("     waiting for the inventory dashboard.");
        var names = await context.Waiter.WaitForCatchUpAsync(
            [typeof(InventoryAdjusted)], Budget, PollInterval, ct);
        Console.WriteLine($"     caught up: {string.Join(", ", names)}.");
    }

    // The process manager can commit a new event after every projection has
    // reached the current head. Wait for evidence in this customer's order.
    // The caller supplies the query for the appropriate tenant.
    public static async Task<OrderDetailView> ForOrderAsync(
        Guid orderId, Guid customerId, string eventType,
        Func<CancellationToken, Task<OrderDetailView?>> read, CancellationToken ct,
        OrderStatus? status = null)
    {
        Console.WriteLine($"     waiting for {eventType} on order {orderId}.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Budget);
        try
        {
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var view = await read(deadline.Token);
                if (view is not null)
                {
                    if (view.Header.OrderId != orderId || view.Header.CustomerId != customerId)
                        throw new InvalidOperationException(
                            $"The detail for order {orderId} does not match the requested order and customer.");
                    if ((status is null || view.Header.Status == status)
                        && view.Timeline.Any(row => row.EventType == eventType))
                        return view;
                }
                await Task.Delay(PollInterval, deadline.Token);
            }
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            var expected = status is null ? eventType : $"{eventType} with status {status}";
            throw new TimeoutException($"Order {orderId} did not show {expected} within {Budget}.", ex);
        }
    }
}
