using EventSourcingCqrs.Domain.Abstractions;
using EventSourcingCqrs.Domain.Fulfillment.Events;
using EventSourcingCqrs.Domain.SharedKernel;

namespace EventSourcingCqrs.Domain.Fulfillment;

public sealed class Shipment : AggregateRoot
{
    private readonly List<ShipmentLine> _lines = [];
    private ShipmentStatus _status;
    private Guid _orderId;

    public IReadOnlyList<ShipmentLine> Lines { get; }
    public ShipmentStatus Status => _status;
    public Guid OrderId => _orderId;

    // Public for event-sourced rehydration. Use Shipment.Schedule(...) to
    // create a new shipment from a command.
    public Shipment() => Lines = _lines.AsReadOnly();

    public static Shipment Schedule(
        Guid shipmentId,
        Guid orderId,
        Address destination,
        IReadOnlyList<ShipmentLine> lines,
        DateTime utcNow)
    {
        CommandInput.RequireId(shipmentId, "Shipment id");
        CommandInput.RequireId(orderId, "Order id");
        CommandInput.RequireAddress(destination);
        if (lines is null || lines.Count == 0)
        {
            throw new DomainException("Cannot schedule shipment: at least one line is required.");
        }
        // Record the same lines we validate, independent of the caller's list.
        var contents = Array.AsReadOnly(lines.ToArray());
        var lineIds = new HashSet<Guid>();
        foreach (var line in contents)
        {
            if (line is null || line.Quantity <= 0)
                throw new DomainException("Shipment lines require a positive quantity.");
            CommandInput.RequireId(line.LineId, "Shipment line id");
            if (line.OrderId != orderId || !lineIds.Add(line.LineId))
                throw new DomainException("Shipment lines must be distinct lines of the same order.");
            CommandInput.RequireText(line.Sku, "Shipment SKU");
        }
        var shipment = new Shipment();
        shipment.Raise(new ShipmentScheduled(shipmentId, orderId, destination, contents, utcNow));
        return shipment;
    }

    public void Dispatch(string carrierReference, DateTime utcNow)
    {
        EnsureInitialized();
        if (_status != ShipmentStatus.Scheduled)
        {
            throw new DomainException($"Cannot dispatch shipment {Id}: shipment is {_status}.");
        }
        if (string.IsNullOrWhiteSpace(carrierReference))
        {
            throw new DomainException($"Cannot dispatch shipment {Id}: carrier reference must be non-empty.");
        }
        CommandInput.RequireSupportedText(carrierReference, "Carrier reference");
        Raise(new ShipmentDispatched(Id, carrierReference, utcNow));
    }

    public void Deliver(DateTime utcNow)
    {
        EnsureInitialized();
        if (_status != ShipmentStatus.Dispatched)
        {
            throw new DomainException($"Cannot deliver shipment {Id}: shipment is {_status}.");
        }
        Raise(new ShipmentDelivered(Id, utcNow));
    }

    // Strict invariant: returns are valid only from Delivered. Mid-transit
    // returns are operational realism deferred, matching Inventory's strict
    // Adjust precedent.
    public void Return(string reason, DateTime utcNow)
    {
        EnsureInitialized();
        if (_status != ShipmentStatus.Delivered)
        {
            throw new DomainException($"Cannot return shipment {Id}: shipment is {_status}.");
        }
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new DomainException($"Cannot return shipment {Id}: reason must be non-empty.");
        }
        CommandInput.RequireSupportedText(reason, "Return reason");
        Raise(new ShipmentReturned(Id, reason, utcNow));
    }

    protected override void Apply(IDomainEvent @event)
    {
        switch (@event)
        {
            case ShipmentScheduled e:
                Id = e.ShipmentId;
                _orderId = e.OrderId;
                _status = ShipmentStatus.Scheduled;
                foreach (var line in e.Lines)
                {
                    _lines.Add(line);
                }
                break;

            case ShipmentDispatched:
                _status = ShipmentStatus.Dispatched;
                break;

            case ShipmentDelivered:
                _status = ShipmentStatus.Delivered;
                break;

            case ShipmentReturned:
                _status = ShipmentStatus.Returned;
                break;

            default:
                throw new InvalidOperationException(
                    $"Shipment does not handle event type {@event.GetType().Name}.");
        }
    }
}
