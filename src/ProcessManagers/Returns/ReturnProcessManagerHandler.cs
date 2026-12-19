using EventSourcingCqrs.Application.Commands.Billing;
using EventSourcingCqrs.Application.Commands.Fulfillment;
using EventSourcingCqrs.Domain.Abstractions;
using EventSourcingCqrs.Domain.Billing.ReadModels;
using EventSourcingCqrs.Domain.Fulfillment;
using EventSourcingCqrs.Domain.Fulfillment.Events;
using EventSourcingCqrs.Domain.Fulfillment.ReadModels;

namespace EventSourcingCqrs.ProcessManagers.Returns;

// Drives ReturnProcessManager on ShipmentReturned. ShipmentReturned carries only a
// ShipmentId, so the handler loads the Shipment to recover the OrderId and the
// returned lines, then restocks each line and voids the payment. PaymentId comes
// from the OrderIdToPaymentId read model, not the OrderFulfillment PM's state:
// cross-PM data acquisition is contract-mediated (commit 26a). Pattern A
// throughout, terminal-guarded for redelivery. Any step failure routes to Stuck;
// there is no compensation (Decision 12).
//
// Not DI-registered here; registration and dispatcher routing land at commit 27.
public sealed class ReturnProcessManagerHandler : IProcessManagerHandler<ShipmentReturned>
{
    // Declared on the handler contract (ADR 0042): the dispatcher reads it to build the caused-event
    // context this PM's own writes are stamped from, and the handler passes it to the caused bus for
    // the commands it dispatches. One identity, both uses.
    public SystemActor Actor => SystemActors.Return;

    private readonly ICausedCommandBus _bus;
    private readonly IProcessManagerRepository<ReturnProcessManager> _pms;
    private readonly IEventStoreRepository<Shipment> _shipments;
    private readonly ISkuToInventoryIdStore _skuLookup;
    private readonly IOrderIdToPaymentIdStore _paymentLookup;

    public ReturnProcessManagerHandler(
        ICausedCommandBus bus,
        IProcessManagerRepository<ReturnProcessManager> pms,
        IEventStoreRepository<Shipment> shipments,
        ISkuToInventoryIdStore skuLookup,
        IOrderIdToPaymentIdStore paymentLookup)
    {
        _bus = bus;
        _pms = pms;
        _shipments = shipments;
        _skuLookup = skuLookup;
        _paymentLookup = paymentLookup;
    }

    public async Task HandleAsync(EventContext<ShipmentReturned> context, CancellationToken ct)
    {
        var e = context.Event;
        var shipment = await _shipments.LoadAsync(e.ShipmentId, ct)
            ?? throw new InvalidOperationException(
                $"Shipment {e.ShipmentId} not found handling ShipmentReturned.");
        var stream = ReturnStreams.For(context.Metadata.Tenant, shipment.OrderId);
        var pm = await _pms.LoadOrNewAsync(stream, ReturnStreams.New, ct);

        if (pm.State is ReturnState.Completed or ReturnState.Stuck)
        {
            // Terminal: redelivery, or a re-return of an already-handled shipment.
            return;
        }

        if (pm.State == ReturnState.NotStarted)
        {
            pm.Start(shipment.OrderId);   // -> RestockingInventory
            await _pms.SaveAsync(pm, ct);
        }

        if (pm.State == ReturnState.RestockingInventory)
        {
            if (!await RestockAsync(pm, shipment, context.Metadata, stream, ct))
            {
                return;   // a line failed; MarkStuck saved inside RestockAsync
            }
            pm.RecordRestock();           // -> VoidingPayment
            await _pms.SaveAsync(pm, ct);
        }

        if (pm.State == ReturnState.VoidingPayment)
        {
            var paymentId = await _paymentLookup.GetPaymentIdAsync(shipment.OrderId, ct);
            if (paymentId is null)
            {
                pm.MarkStuck($"No payment mapping for order {shipment.OrderId}.");
                await _pms.SaveAsync(pm, ct);
                return;
            }

            var outcome = await _bus.TrySendAsync(
                new VoidPayment(paymentId.Value, $"Void for returned order {shipment.OrderId}."),
                context.Metadata, Actor,
                IdempotencyKeys.ForProcessManager(stream, ReturnSteps.VoidPayment), ct);
            if (!outcome.IsSuccess)
            {
                pm.MarkStuck(
                    $"Void payment failed for order {shipment.OrderId}: {outcome.Failure!.Message}");
                await _pms.SaveAsync(pm, ct);
                return;
            }

            pm.RecordVoid();
            pm.Complete();                // -> Completed
            await _pms.SaveAsync(pm, ct);
        }
    }

    // A missing SKU or domain rejection marks the return Stuck. Record the
    // successful restocks for triage. A storage conflict escapes for retry
    // with the same per-line receipts, preserving work that already committed.
    private async Task<bool> RestockAsync(
        ReturnProcessManager pm,
        Shipment shipment,
        EventMetadata causing,
        StreamId stream,
        CancellationToken ct)
    {
        Task RestockLineAsync(ShipmentLine line, Guid inventoryId) => _bus.SendAsync(
            new AdjustInventory(inventoryId, line.Quantity, $"Restock for returned order {shipment.OrderId}."),
            causing, Actor, IdempotencyKeys.ForProcessManager(stream, ReturnSteps.Restock, line.LineId), ct);

        var failures = new List<string>();
        await foreach (var (line, inventoryId, rejection) in
            InventoryLineDispatch.RunAsync(shipment.Lines, _skuLookup, RestockLineAsync, ct))
        {
            if (inventoryId is null)
                failures.Add($"line {line.LineId:N}: no inventory mapping for SKU {line.Sku}");
            else if (rejection is not null)
                failures.Add($"line {line.LineId:N}: {rejection.Message}");
        }
        if (failures.Count == 0)
            return true;

        var detail = string.Join("; ", failures);
        var restocked = shipment.Lines.Count - failures.Count;
        pm.MarkStuck(
            $"Restock for order {shipment.OrderId} could not complete: {detail}. " +
            $"{restocked} line(s) were restocked and are not reversed.");
        await _pms.SaveAsync(pm, ct);
        return false;
    }
}
