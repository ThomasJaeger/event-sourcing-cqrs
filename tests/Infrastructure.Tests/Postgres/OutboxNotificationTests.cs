using System.Text.Json;
using EventSourcingCqrs.Domain.Abstractions;
using EventSourcingCqrs.Infrastructure.EventStore.Postgres;
using EventSourcingCqrs.Infrastructure.Versioning;
using EventSourcingCqrs.TestInfrastructure;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Xunit;
using static EventSourcingCqrs.Infrastructure.Tests.Postgres.PostgresEventStoreTestKit;

namespace EventSourcingCqrs.Infrastructure.Tests.Postgres;

// LISTEN/NOTIFY behaviour for OutboxProcessor: a wake on insert and a
// reconnect after the listener's backend session is terminated. Both tests
// run the processor's full StartAsync path (not the ProcessBatchAsync
// direct-call path the OutboxProcessorTests use), because the listener is
// what's under test. IdlePollInterval is raised to 30 seconds so any wake
// within the 2-second poll budget can only be the notification.
public class OutboxNotificationTests : IClassFixture<PostgresFixture>
{
    // The channel OutboxProcessorOptions defaults to; BuildProcessor does not override it.
    private const string ChannelName = "outbox_pending";

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan PollBudget = TimeSpan.FromSeconds(2);

    private readonly PostgresFixture _fixture;

    public OutboxNotificationTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task A_rejected_listen_returns_the_connection_to_the_pool()
    {
        var settings = new NpgsqlConnectionStringBuilder(await _fixture.CreateMigratedDatabaseAsync())
        {
            MaxPoolSize = 1,
            Timeout = 2
        };
        await using var dataSource = NpgsqlDataSource.Create(settings.ConnectionString);
        // LISTEN "" fails after the connection has been leased.
        using var processor = BuildProcessor(dataSource, new RecordingDispatcher(), channel: "");
        Func<Task> start = () => processor.StartAsync(default);
        await start.Should().ThrowAsync<PostgresException>();

        await using var connection = await dataSource.OpenConnectionAsync();
        connection.State.Should().Be(System.Data.ConnectionState.Open);
    }

    [Fact]
    public async Task Notification_wakes_processor_well_within_idle_poll_interval()
    {
        var connStr = await _fixture.CreateMigratedDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(connStr);
        var dispatcher = new RecordingDispatcher();
        var processor = BuildProcessor(dataSource, dispatcher);
        using var cts = new CancellationTokenSource();
        await processor.StartAsync(cts.Token);
        try
        {
            // Insert via raw SQL so the trigger fires; the helper goes
            // through INSERT against event_store.outbox.
            var outboxId = await SeedOutboxRowAsync(
                dataSource, Guid.NewGuid(), new TestPayload(Guid.NewGuid(), 1m));

            var sentUtc = await PollForSentAsync(dataSource, outboxId, PollBudget);

            // The IdlePollInterval timer is set to 30 seconds; landing inside
            // the 2-second poll budget is only possible via LISTEN/NOTIFY.
            sentUtc.Should().NotBeNull(
                "LISTEN/NOTIFY should wake the processor within {0}, well under the {1} idle-poll timer",
                PollBudget, TimeSpan.FromSeconds(30));
        }
        finally
        {
            await processor.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Reconnect_after_listener_connection_drop_restores_wakeups()
    {
        var connStr = await _fixture.CreateMigratedDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(connStr);
        var dispatcher = new RecordingDispatcher();
        var processor = BuildProcessor(dataSource, dispatcher);
        using var cts = new CancellationTokenSource();
        await processor.StartAsync(cts.Token);
        try
        {
            // Observe the listener's backend rather than sleeping until it is probably
            // there. Its pid is what makes the reconnect observable below.
            var originalPids = await PostgresListenerProbe.WaitForListenersAsync(
                connStr, ChannelName);

            var terminatedCount = await PostgresListenerProbe.TerminateAsync(
                connStr, originalPids);
            terminatedCount.Should().Be(
                originalPids.Count,
                "the listener session must be visible to pg_terminate_backend");

            // Wait for a listener that is not the one just killed, so the wait cannot
            // be satisfied by the session that was supposed to have died.
            await PostgresListenerProbe.WaitForListenersAsync(
                connStr, ChannelName, excluding: originalPids);

            var outboxId = await SeedOutboxRowAsync(
                dataSource, Guid.NewGuid(), new TestPayload(Guid.NewGuid(), 2m));

            var sentUtc = await PollForSentAsync(dataSource, outboxId, PollBudget);

            sentUtc.Should().NotBeNull(
                "after a pg_terminate_backend on the listener session, the reconnect path should restore LISTEN/NOTIFY wakeups");
        }
        finally
        {
            await processor.StopAsync(CancellationToken.None);
        }
    }

    private static OutboxProcessor BuildProcessor(
        NpgsqlDataSource dataSource, RecordingDispatcher dispatcher, string channel = "outbox_pending")
    {
        var options = Options.Create(new OutboxProcessorOptions
        {
            // 30s so any sub-second wake must be the notification, not the timer.
            IdlePollInterval = TimeSpan.FromSeconds(30),
            NotificationChannelName = channel,
        });
        return new OutboxProcessor(
            new NpgsqlConnectionFactory(dataSource),
            dispatcher,
            CreateRegistry(),
            CreateJsonOptions(),
            new OutboxRetryPolicy(),
            options,
            NullLogger<OutboxProcessor>.Instance,
            new EventUpcasterPipeline(CreateRegistry(), []));
    }

    private static async Task<DateTime?> PollForSentAsync(
        NpgsqlDataSource dataSource, long outboxId, TimeSpan budget)
    {
        var deadline = DateTime.UtcNow + budget;
        while (DateTime.UtcNow < deadline)
        {
            var sentUtc = await ReadSentUtcAsync(dataSource, outboxId);
            if (sentUtc is not null)
            {
                return sentUtc;
            }
            await Task.Delay(PollInterval);
        }
        return await ReadSentUtcAsync(dataSource, outboxId);
    }

    private static async Task<DateTime?> ReadSentUtcAsync(
        NpgsqlDataSource dataSource, long outboxId)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT sent_utc FROM event_store.outbox WHERE outbox_id = @id";
        cmd.Parameters.AddWithValue("id", NpgsqlDbType.Bigint, outboxId);
        var result = await cmd.ExecuteScalarAsync();
        if (result is null or DBNull) return null;
        return DateTime.SpecifyKind((DateTime)result, DateTimeKind.Utc);
    }

    private static async Task<long> SeedOutboxRowAsync(
        NpgsqlDataSource dataSource, Guid eventId, IDomainEvent payload)
    {
        var when = new DateTime(2026, 5, 16, 12, 0, 0, DateTimeKind.Utc);
        var json = CreateJsonOptions();
        var payloadJson = JsonSerializer.Serialize(payload, payload.GetType(), json);
        var metadata = new EventMetadata(
            EventId: eventId,
            CorrelationId: Guid.NewGuid(),
            CausationId: Guid.NewGuid(),
            ActorId: Guid.Empty,
            Source: "test",
            OccurredUtc: when,
            Tenant: WellKnownTenants.Default);
        var metadataJson = JsonSerializer.Serialize(metadata, json);

        await using var conn = await dataSource.OpenConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "INSERT INTO event_store.outbox " +
            "(event_id, event_type, payload, metadata, occurred_utc, global_position) " +
            "VALUES (@event_id, @event_type, @payload, @metadata, @occurred_utc, @global_position) " +
            "RETURNING outbox_id";
        cmd.Parameters.AddWithValue("event_id", NpgsqlDbType.Uuid, eventId);
        cmd.Parameters.AddWithValue("event_type", NpgsqlDbType.Text, payload.GetType().Name);
        cmd.Parameters.AddWithValue("payload", NpgsqlDbType.Jsonb, payloadJson);
        cmd.Parameters.AddWithValue("metadata", NpgsqlDbType.Jsonb, metadataJson);
        cmd.Parameters.AddWithValue("occurred_utc", NpgsqlDbType.TimestampTz, when);
        cmd.Parameters.AddWithValue("global_position", NpgsqlDbType.Bigint, 1L);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }
}
