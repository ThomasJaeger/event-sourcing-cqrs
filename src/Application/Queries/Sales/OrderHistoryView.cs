using EventSourcingCqrs.Domain.Sales;
using EventSourcingCqrs.Domain.SharedKernel;

namespace EventSourcingCqrs.Application.Queries.Sales;

public sealed record OrderHistoryView(Guid OrderId, IReadOnlyList<OrderHistoryStep> Steps)
{
    // Only the authenticated query can supply a console link target for this tenant.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? InspectionStreamId { get; init; }
}

public sealed record OrderHistoryStep(
    int Version, DateTime OccurredUtc, string Description, OrderSnapshot Snapshot, Money Total);
