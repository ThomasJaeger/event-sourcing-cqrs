using EventSourcingCqrs.Domain.Abstractions;
using EventSourcingCqrs.Domain.Fulfillment;
using EventSourcingCqrs.Domain.Fulfillment.Events;
using EventSourcingCqrs.Domain.Fulfillment.ReadModels;
using EventSourcingCqrs.Hosts.Workers;
using EventSourcingCqrs.Projections.Infrastructure;
using EventSourcingCqrs.TestInfrastructure;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace EventSourcingCqrs.Workers.Tests;

public sealed class WorkerHealthIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task A_retry_blocks_both_tenants_and_recovers_without_moving_a_checkpoint_by_hand()
    {
        // Separate databases catch a dashboard accidentally querying the read
        // side's empty outbox instead of the database receiving the appends.
        var events = await fixture.CreateMigratedDatabaseAsync();
        var reads = await fixture.CreateMigratedDatabaseAsync();
        using var host = WorkersHostFactory.Build(EventStoreProvider.Postgres, events, reads);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var services = host.Services;
        var health = new WorkerHealthReader(services.GetRequiredService<IDispatchHealthReader>(),
            services.GetRequiredService<IScheduleHealthReader>(), services.GetRequiredService<IConsumerProgressReader>(),
            WorkerHealthPolicy.FromSeconds("1"), TimeProvider.System);
        await using var db = NpgsqlDataSource.Create(reads);
        await using var hold = db.CreateCommand("""
            ALTER TABLE read_models.inventory_dashboard ADD CONSTRAINT hold_first CHECK (sku <> 'HELD')
            """);
        await hold.ExecuteNonQueryAsync(ct);

        async Task<WorkerHealth> WaitFor(Func<WorkerHealth, bool> condition)
        {
            while (true)
            {
                var value = await health.ReadAsync(ct);
                if (condition(value)) return value;
                await Task.Delay(50, ct);
            }
        }

        await host.StartAsync(ct);
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(1.1), ct);
            (await health.ReadAsync(ct)).Status.Should().Be("Idle");
            var seed = new HostEventSeed(services, DateTime.UnixEpoch, "historical-import");
            async Task<Guid> Append(TenantId tenant, string sku)
            {
                var id = Guid.NewGuid();
                await seed.AppendAsync(StreamId.ForAggregate<Inventory>(tenant, id),
                    [new InventoryCreated(id, sku, DateTime.UnixEpoch)], tenant, ct: ct);
                return id;
            }

            var first = WellKnownTenants.Default;
            var second = TenantId.From(Guid.NewGuid());
            var firstId = await Append(first, "HELD");
            var retry = await WaitFor(h => h.Dispatch.Attempts > 0);
            retry.Dispatch.PendingSinceUtc.Should().BeAfter(DateTimeOffset.UnixEpoch.AddYears(1));
            retry.Dispatch.RetryAtUtc.Should().NotBeNull();
            var secondId = await Append(second, "OTHER");
            var blocked = await WaitFor(h => h.NeedsAttention);
            blocked.Dispatch.PendingPosition.Should().Be(retry.Dispatch.PendingPosition);
            blocked.Dispatch.Quarantined.Should().Be(0);
            blocked.OldestDispatchAge.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(1));

            var tenants = services.GetRequiredService<ICurrentTenantAccessor>();
            var dashboard = services.GetRequiredService<IInventoryDashboardStore>();
            tenants.Current = second;
            (await dashboard.GetBySkuAsync("OTHER", ct)).Should().BeNull();

            await using var release = db.CreateCommand("ALTER TABLE read_models.inventory_dashboard DROP CONSTRAINT hold_first");
            await release.ExecuteNonQueryAsync(ct);
            var caughtUp = await WaitFor(h => h.Status == "Idle");
            caughtUp.Dispatch.LastSuccessUtc.Should().NotBeNull();
            var progress = caughtUp.Consumers.Single(c => c.Name == ProjectionNames.InventoryDashboard);
            progress.Position.Should().BeGreaterThan(blocked.Dispatch.PendingPosition!.Value);
            progress.LastSuccessUtc.Should().NotBeNull();
            (await dashboard.GetBySkuAsync("OTHER", ct))!.InventoryId.Should().Be(secondId);
            tenants.Current = first;
            (await dashboard.GetBySkuAsync("HELD", ct))!.InventoryId.Should().Be(firstId);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }
}
