using EventSourcingCqrs.Domain.Abstractions;

namespace EventSourcingCqrs.Domain.Sales.Events;

// Historical v1 drafts have no channel. Preserve one if supplied by a legacy
// migration writer that stamped a current payload with the old version.
public sealed class OrderDraftedV1ToV2 : Upcaster<OrderDraftedV1, OrderDrafted>
{
    public override OrderDrafted Upcast(OrderDraftedV1 from)
        => new(from.OrderId, from.CustomerId, from.DraftedUtc, from.Channel ?? OrderDrafted.UnknownChannel);
}
