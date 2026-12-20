namespace EventSourcingCqrs.Domain.Abstractions;

public interface IIdempotencyStore
{
    // Atomically bind the first request before calling any handler. A repeated
    // claim returns the original binding even if its completion cache is gone.
    Task<CommandClaim> ClaimAsync(
        TenantId tenant, string idempotencyKey, string fingerprint, CancellationToken ct);

    // These operations concern only the completion cache.
    Task<bool> ExistsAsync(TenantId tenant, string idempotencyKey, CancellationToken ct);

    Task<bool> TryRecordAsync(
        TenantId tenant, string idempotencyKey, string commandType, CancellationToken ct);
}

// A null fingerprint denotes a pre-upgrade receipt with unknown inputs.
public sealed record CommandClaim(string? Fingerprint, bool Completed);
