namespace EventSourcingCqrs.Hosts.AdminConsole.Browser;

// Display the active provider and the capabilities registered by the host.
internal sealed record ConsoleStore(string Name, bool CanTrace, bool CanAudit, bool CanCompare);
