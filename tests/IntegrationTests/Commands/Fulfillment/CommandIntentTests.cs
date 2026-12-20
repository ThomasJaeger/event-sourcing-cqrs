using System.Net;
using System.Text.Json;
using EventSourcingCqrs.Application.Commands.Fulfillment;
using EventSourcingCqrs.Domain.Abstractions;
using EventSourcingCqrs.Domain.Fulfillment;
using EventSourcingCqrs.IntegrationTests.Authentication;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace EventSourcingCqrs.IntegrationTests.Commands.Fulfillment;

public sealed class CommandIntentTests(ApiFixture fixture) : IClassFixture<ApiFixture>
{
    private IEventStore Store => fixture.Factory.Services.GetRequiredService<IEventStore>();

    private static StreamId Stream(Guid id) => StreamId.ForAggregate<Inventory>(WellKnownTenants.Default, id);

    private static object Adjust(Guid inventoryId, int quantityDelta = 5)
        => new { inventoryId, quantityDelta, reason = "return" };

    private static async Task ExpectConflict(Task<HttpResponseMessage> call, string code = "IDEMPOTENCY_CONFLICT")
    {
        using var response = await call;
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("code").GetString().Should().Be(code);
    }

    [Fact]
    public async Task Changes_to_actor_type_target_or_inputs_conflict_even_during_receipt_repair()
    {
        using var client = fixture.Factory.CreateClient();
        var key = Guid.NewGuid().ToString();
        var id = Guid.NewGuid();
        var other = Guid.NewGuid();
        var actor = Guid.NewGuid();
        await fixture.SeedRoleAsync(actor, Role.Admin);
        await InventorySetup.CreateAsync(client, id);
        await InventorySetup.CreateAsync(client, other);

        async Task Retry()
        {
            using var response = await client.PostCommandAsync("AdjustInventory", Adjust(id), key);
            response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        }

        async Task RejectChanges()
        {
            await ExpectConflict(client.PostCommandAsync("AdjustInventory", Adjust(id, 6), key));
            await ExpectConflict(client.PostCommandAsync("AdjustInventory", Adjust(other), key));
            await ExpectConflict(client.PostCommandAsync("AdjustInventory", Adjust(id), key, actorId: actor));
            await ExpectConflict(client.PostCommandAsync("CreateInventory", new { inventoryId = id, sku = "other" }, key));
        }

        await Retry();
        await Retry();
        await RejectChanges();

        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var dropCache = new NpgsqlCommand(
            "DELETE FROM event_store.command_idempotency WHERE idempotency_key = @key", connection);
        dropCache.Parameters.AddWithValue("key", key);
        (await dropCache.ExecuteNonQueryAsync()).Should().Be(1);
        await RejectChanges();
        await Retry();
        var cache = fixture.Factory.Services.GetRequiredService<IIdempotencyStore>();
        (await cache.ExistsAsync(WellKnownTenants.Default, key, default)).Should().BeTrue();
        await RejectChanges();
        var history = await Store.ReadStreamAsync(Stream(id));
        history.Should().HaveCount(2);
        history[1].Metadata.CommandFingerprint.Should().MatchRegex("^v1:[0-9A-F]{64}$");
        (await Store.ReadStreamAsync(Stream(other))).Should().HaveCount(1);

        var tenant = TenantId.From(Guid.NewGuid());
        var bus = fixture.Factory.Services.GetRequiredService<ICommandBus>();
        await bus.SendAsync(new CreateInventory(other, "different"), ForwardedIdentityTestHeader.DefaultActorId,
            [Role.Admin], tenant, key, default);
        (await Store.ReadStreamAsync(StreamId.ForAggregate<Inventory>(tenant, other))).Should().HaveCount(1);
    }

    [Fact]
    public async Task Different_first_attempts_cannot_both_commit_even_on_different_streams()
    {
        using var a = fixture.Factory.CreateClient();
        using var b = fixture.Factory.CreateClient();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await InventorySetup.CreateAsync(a, first);
        await InventorySetup.CreateAsync(b, second);
        var key = Guid.NewGuid().ToString();
        var results = await Task.WhenAll(a.PostCommandAsync("AdjustInventory", Adjust(first), key),
            b.PostCommandAsync("AdjustInventory", Adjust(second), key));
        results.Select(r => r.StatusCode).Should().BeEquivalentTo([HttpStatusCode.Accepted, HttpStatusCode.Conflict]);
        var streams = await Task.WhenAll(Store.ReadStreamAsync(Stream(first)), Store.ReadStreamAsync(Stream(second)));
        streams.Select(s => s.Count).Should().BeEquivalentTo([1, 2]);
        streams[Array.FindIndex(results, r => r.StatusCode == HttpStatusCode.Accepted)].Should().HaveCount(2);
        foreach (var response in results) response.Dispose();
    }

    [Fact]
    public async Task Unverifiable_legacy_receipt_cannot_be_adopted_by_a_new_request()
    {
        using var client = fixture.Factory.CreateClient();
        var key = Guid.NewGuid().ToString();
        var cache = fixture.Factory.Services.GetRequiredService<IIdempotencyStore>();
        await cache.TryRecordAsync(WellKnownTenants.Default, key, "AdjustInventory", default);
        await ExpectConflict(client.PostCommandAsync("AdjustInventory", Adjust(Guid.NewGuid()), key),
            "IDEMPOTENCY_UNVERIFIED");
    }
}
