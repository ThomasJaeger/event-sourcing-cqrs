namespace EventSourcingCqrs.Domain.Abstractions;

public sealed class IdempotencyConflictException(bool unverified) : Exception(unverified
    ? "The original request for this key cannot be verified. Reconcile its outcome before retrying."
    : "This key belongs to a different request. Use a new key for a new operation.")
{
    public bool Unverified { get; } = unverified;

    public static void EnsureMatch(string? stored, string requested)
    {
        if (!string.Equals(stored, requested, StringComparison.Ordinal))
            throw new IdempotencyConflictException(stored is null);
    }
}
