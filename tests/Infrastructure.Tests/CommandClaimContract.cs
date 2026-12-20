using EventSourcingCqrs.Domain.Abstractions;
using FluentAssertions;

namespace EventSourcingCqrs.Infrastructure.Tests;

internal static class CommandClaimContract
{
    public static async Task VerifyAsync(IIdempotencyStore store)
    {
        var tenant = WellKnownTenants.Default;
        const string key = "Stock-支払い-🚀";
        var requests = Enumerable.Range(1, 24).Select(i => $"v1:{i}").ToArray();
        var claims = await Task.WhenAll(requests.Select(input => store.ClaimAsync(tenant, key, input, default)));
        var winner = claims[0].Fingerprint;
        winner.Should().BeOneOf(requests);
        claims.Should().OnlyContain(c => c.Fingerprint == winner && !c.Completed);
        (await store.TryRecordAsync(tenant, key, "AdjustInventory", default)).Should().BeTrue();
        (await store.ClaimAsync(tenant, key, "other", default)).Should().Be(new CommandClaim(winner, true));

        var other = new CommandClaim("other", false);
        (await store.ClaimAsync(TenantId.From(Guid.NewGuid()), key, "other", default)).Should().Be(other);
        (await store.ClaimAsync(tenant, key.ToLowerInvariant(), "other", default)).Should().Be(other);
        (await store.ClaimAsync(tenant, key + " ", "other", default)).Should().Be(other);

        // A completion written by an older writer after migration has no known inputs.
        await store.TryRecordAsync(tenant, "older", "PlaceOrder", default);
        (await store.ClaimAsync(tenant, "older", "attempt", default)).Should().Be(new CommandClaim(null, true));
    }
}
