using EventSourcingCqrs.Application.Queries.Sales;
using EventSourcingCqrs.Domain.Abstractions;

namespace EventSourcingCqrs.Hosts.AdminConsole.Browser;

public enum StreamInspectionOutcome
{
    Found,
    Empty,
    ProcessManagerUnsupported,
    InvalidFormat,
}

public sealed record OrderChange(OrderHistoryStep? Before, OrderHistoryStep After);

public sealed record StreamInspectionResult(
    StreamInspectionOutcome Outcome,
    IReadOnlyList<EventHeader> Events,
    int UpperVersion = 0,
    int SelectedVersion = 0,
    bool MissingVersion = false)
{
    public const int PageSize = 8;
}
