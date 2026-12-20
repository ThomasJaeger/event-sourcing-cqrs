using EventSourcingCqrs.Domain.Abstractions;

namespace EventSourcingCqrs.Application.Pipelines;

public sealed class IdempotencyBehavior<TCommand>(
    IIdempotencyStore store, ICommandContextAccessor accessor, ICurrentTenantAccessor tenantAccessor)
    : ICommandPipelineBehavior<TCommand> where TCommand : ICommand
{
    public async Task HandleAsync(TCommand command, CommandHandlerDelegate next, CancellationToken ct)
    {
        var context = accessor.Current;
        var key = context?.IdempotencyKey;
        if (string.IsNullOrWhiteSpace(key))
        {
            await next();
            return;
        }

        if (IdempotencyKeys.GetValidationError(key) is { } error)
            throw new ValidationException([new ValidationError("IdempotencyKey", error)]);

        var tenant = tenantAccessor.Current ?? throw new MissingTenantContextException();
        var fingerprint = CommandFingerprint.Create(command, context!);
        var claim = await store.ClaimAsync(tenant, key, fingerprint, ct);
        IdempotencyConflictException.EnsureMatch(claim.Fingerprint, fingerprint);
        if (claim.Completed) return;

        // The key stays bound across a crash or a lost acknowledgement. Two
        // identical attempts can race only on the same aggregate. Its expected
        // version and receipt protect the append even after a cache eviction.
        accessor.Current = new BoundContext(context!, fingerprint);
        try
        {
            await next();
        }
        catch (CommandAlreadyCommittedException)
        {
            // The repository verified the receipt. Repair the completion cache.
        }
        finally
        {
            accessor.Current = context;
        }

        await store.TryRecordAsync(tenant, key, typeof(TCommand).Name, ct);
    }

    private sealed class BoundContext(ICommandContext source, string fingerprint) : ICommandContext
    {
        public string CommandFingerprint => fingerprint;
        public string? IdempotencyKey => source.IdempotencyKey;
        public Guid ActorId => source.ActorId;
        public Guid CorrelationId => source.CorrelationId;
        public Guid CausationCommandId => source.CausationCommandId;
        public IReadOnlyCollection<Role> Roles => source.Roles;
        public DispatchAuthorizationMode AuthorizationMode => source.AuthorizationMode;
        public string ServiceName => source.ServiceName;
        public DateTimeOffset UtcNow() => source.UtcNow();
    }
}
