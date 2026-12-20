using EventSourcingCqrs.Domain.Abstractions;
using EventSourcingCqrs.Infrastructure.EventStore.Postgres;
using EventSourcingCqrs.Infrastructure.Migrations.Postgres;
using EventSourcingCqrs.TestInfrastructure;
using FluentAssertions;
using Npgsql;
using Xunit;

namespace EventSourcingCqrs.Infrastructure.Tests.Postgres;

public class PostgresMigrationRunnerTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public PostgresMigrationRunnerTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task Existing_receipts_are_preserved_and_cannot_be_rebound_to_arbitrary_inputs()
    {
        var connectionString = await _fixture.CreateDatabaseAsync();
        var options = new MigrationRunnerOptions { ConnectionString = connectionString };
        var baseline = new MigrationRunner(typeof(PostgresMigrationRunnerTests).Assembly, "Tests.Upgrade.Postgres.");
        await baseline.RunPendingAsync(options, default);
        var tenant = WellKnownTenants.Default;
        await ExecuteAsync(connectionString, """
            INSERT INTO event_store.command_idempotency (tenant_id, idempotency_key, command_type)
            VALUES (@tenant, 'Order-123', 'PlaceOrder')
            """, cmd => cmd.Parameters.AddWithValue("tenant", tenant.Value));
        var runner = new MigrationRunner(EventStorePostgresMigrations.Assembly, EventStorePostgresMigrations.ResourcePrefix);
        await runner.RunPendingAsync(options, default);

        await using var source = NpgsqlDataSource.Create(connectionString);
        var store = new PostgresIdempotencyStore(new NpgsqlConnectionFactory(source));
        (await store.ClaimAsync(tenant, "Order-123", "new", default)).Should().Be(new CommandClaim(null, true));
        await ExecuteAsync(connectionString, "DELETE FROM event_store.command_idempotency", _ => { });
        (await store.ClaimAsync(tenant, "Order-123", "new", default)).Should().Be(new CommandClaim(null, false));
    }

    [Fact]
    public async Task Upgrading_a_populated_customer_summary_preserves_all_four_decimal_places()
    {
        var connectionString = await _fixture.CreateDatabaseAsync();
        var options = new MigrationRunnerOptions { ConnectionString = connectionString };
        var baseline = new MigrationRunner(typeof(PostgresMigrationRunnerTests).Assembly, "Tests.Upgrade.Postgres.");
        await baseline.RunPendingAsync(options, default);
        (await ReadSchemaMigrationsAsync(connectionString)).Should().HaveCount(29);

        var customer = Guid.NewGuid();
        await ExecuteAsync(connectionString, """
            INSERT INTO read_models.customer_summary
                (customer_id, order_count, lifetime_value_amount, lifetime_value_currency, last_order_utc, last_updated_utc)
            VALUES (@customer, 1, 60000000000000.1234, 'USD', now(), now())
            """, cmd => cmd.Parameters.AddWithValue("customer", customer));

        var runner = new MigrationRunner(EventStorePostgresMigrations.Assembly, EventStorePostgresMigrations.ResourcePrefix);
        await runner.RunPendingAsync(options, default);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var update = new NpgsqlCommand("""
            UPDATE read_models.customer_summary
            SET order_count = order_count + 1, lifetime_value_amount = lifetime_value_amount + 60000000000000.1234
            WHERE customer_id = @customer
            RETURNING lifetime_value_amount
            """, connection);
        update.Parameters.AddWithValue("customer", customer);
        (await update.ExecuteScalarAsync()).Should().Be(120000000000000.2468m);
    }

    [Fact]
    public async Task First_run_applies_all_migrations_in_order_to_empty_database()
    {
        var connStr = await _fixture.CreateDatabaseAsync();
        var log = new List<string>();
        var runner = new MigrationRunner(
            EventStorePostgresMigrations.Assembly,
            EventStorePostgresMigrations.ResourcePrefix);

        await runner.RunPendingAsync(
            new MigrationRunnerOptions { ConnectionString = connStr, Log = log.Add },
            CancellationToken.None);

        (await TableExistsAsync(connStr, "event_store.events")).Should().BeTrue();
        (await TableExistsAsync(connStr, "event_store.outbox")).Should().BeTrue();
        (await TableExistsAsync(connStr, "event_store.outbox_quarantine")).Should().BeTrue();
        (await TableExistsAsync(connStr, "event_store.schema_migrations")).Should().BeTrue();

        // Constraints carry the PRIMARY KEY and UNIQUE semantics. Asserting
        // against pg_constraint (not pg_indexes) catches a regression that
        // replaces CONSTRAINT pk_events PRIMARY KEY (...) with a bare
        // CREATE INDEX of the same name; the latter would still satisfy a
        // name-only pg_indexes check while losing the PK semantics.
        var constraints = await ReadEventStoreConstraintNamesAsync(connStr);
        constraints.Should().BeEquivalentTo(new[]
        {
            "pk_events",
            "uq_events_stream_version",
            "uq_events_event_id",
            "pk_outbox",
            "uq_outbox_event_id",
            "pk_outbox_quarantine",
            "pk_schema_migrations",
            "pk_command_idempotency",
            "pk_command_intents",
            "pk_delayed_commands",
            "pk_delayed_commands_quarantine",
            "pk_snapshots",
        });

        // Standalone (non-constraint) indexes.
        var indexes = await ReadEventStoreNonConstraintIndexNamesAsync(connStr);
        indexes.Should().BeEquivalentTo(new[]
        {
            "ix_events_correlation_id",
            "ix_events_tenant_id",
            "ix_outbox_pending",
            "ix_outbox_correlation",
            "ix_outbox_last_sent",
            "ix_command_idempotency_processed_utc",
            "ix_delayed_commands_due",
            "ix_delayed_commands_by_stream",
        });

        // ix_outbox_pending's partial predicate is the point of the index.
        // A regression that drops WHERE sent_utc IS NULL but keeps the name
        // would pass the name-only check above; pg_indexes.indexdef catches
        // it.
        var pendingDef = await ReadIndexDefAsync(connStr, "ix_outbox_pending");
        pendingDef.Should().Contain("sent_utc IS NULL");

        var rows = await ReadSchemaMigrationsAsync(connStr);
        rows.Should().HaveCount(32);
        rows[0].Version.Should().Be(1);
        rows[0].Name.Should().Be("initial_event_store");
        rows[0].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");
        rows[1].Version.Should().Be(2);
        rows[1].Name.Should().Be("add_outbox_global_position");
        rows[1].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");
        rows[2].Version.Should().Be(3);
        rows[2].Name.Should().Be("initial_read_models");
        rows[2].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");
        rows[3].Version.Should().Be(4);
        rows[3].Name.Should().Be("add_order_list_read_model");
        rows[3].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");
        rows[4].Version.Should().Be(5);
        rows[4].Name.Should().Be("add_outbox_notify_trigger");
        rows[4].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");
        rows[5].Version.Should().Be(6);
        rows[5].Name.Should().Be("stream_id_to_text");
        rows[5].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");
        rows[6].Version.Should().Be(7);
        rows[6].Name.Should().Be("add_command_idempotency");
        rows[6].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");
        rows[7].Version.Should().Be(8);
        rows[7].Name.Should().Be("add_delayed_commands");
        rows[7].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");
        rows[8].Version.Should().Be(9);
        rows[8].Name.Should().Be("add_sku_to_inventory_id_lookup");
        rows[8].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");
        rows[9].Version.Should().Be(10);
        rows[9].Name.Should().Be("add_order_id_to_payment_id_lookup");
        rows[9].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");
        rows[10].Version.Should().Be(11);
        rows[10].Name.Should().Be("add_order_list_return_state");
        rows[10].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");
        rows[11].Version.Should().Be(12);
        rows[11].Name.Should().Be("add_customer_summary");
        rows[11].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");
        rows[12].Version.Should().Be(13);
        rows[12].Name.Should().Be("add_inventory_dashboard");
        rows[12].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");
        rows[13].Version.Should().Be(14);
        rows[13].Name.Should().Be("add_order_detail");
        rows[13].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");
        rows[14].Version.Should().Be(15);
        rows[14].Name.Should().Be("add_current_user_roles");
        rows[14].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");
        rows[15].Version.Should().Be(16);
        rows[15].Name.Should().Be("add_events_tenant_id");
        rows[15].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");
        rows[16].Version.Should().Be(17);
        rows[16].Name.Should().Be("add_read_model_tenant_id");
        rows[16].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");
        rows[17].Version.Should().Be(18);
        rows[17].Name.Should().Be("tenant_scoped_sku_uniqueness");
        rows[17].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");
        rows[18].Version.Should().Be(19);
        rows[18].Name.Should().Be("tenant_scoped_command_idempotency");
        rows[18].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");
        rows[19].Version.Should().Be(20);
        rows[19].Name.Should().Be("tenant_scoped_delayed_commands");
        rows[19].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");
        rows[20].Version.Should().Be(21);
        rows[20].Name.Should().Be("create_order_throughput");
        rows[20].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");
        rows[21].Version.Should().Be(22);
        rows[21].Name.Should().Be("add_outbox_event_version");
        rows[21].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");
        rows[22].Version.Should().Be(23);
        rows[22].Name.Should().Be("add_snapshots");
        rows[22].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");
        rows[23].Version.Should().Be(24);
        rows[23].Name.Should().Be("tenant_scoped_order_detail_keys");
        rows[23].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");
        rows[24].Version.Should().Be(25);
        rows[24].Name.Should().Be("tenant_scoped_customer_summary_keys");
        rows[24].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");
        rows[25].Version.Should().Be(26);
        rows[25].Name.Should().Be("tenant_scoped_inventory_dashboard_keys");
        rows[25].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");
        rows[26].Version.Should().Be(27);
        rows[26].Name.Should().Be("tenant_scoped_order_list_keys");
        rows[26].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");
        rows[27].Version.Should().Be(28);
        rows[27].Name.Should().Be("tenant_scoped_order_id_to_payment_id_key");
        rows[27].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");
        rows[28].Version.Should().Be(29);
        rows[28].Name.Should().Be("create_inventory_sku_registry");
        rows[28].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");
        rows[29].Version.Should().Be(30);
        rows[29].Name.Should().Be("widen_customer_lifetime_value");
        rows[29].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");
        rows[30].Version.Should().Be(31);
        rows[30].Name.Should().Be("bind_command_intents");
        rows[30].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");
        rows[31].Version.Should().Be(32);
        rows[31].Name.Should().Be("worker_health");
        rows[31].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");

        log.Should().Contain("Applying 0001 initial_event_store.");
        log.Should().Contain("Applying 0002 add_outbox_global_position.");
        log.Should().Contain("Applying 0003 initial_read_models.");
        log.Should().Contain("Applying 0004 add_order_list_read_model.");
        log.Should().Contain("Applying 0005 add_outbox_notify_trigger.");
        log.Should().Contain("Applying 0006 stream_id_to_text.");
        log.Should().Contain("Applying 0007 add_command_idempotency.");
        log.Should().Contain("Applying 0008 add_delayed_commands.");
        log.Should().Contain("Applying 0009 add_sku_to_inventory_id_lookup.");
        log.Should().Contain("Applying 0010 add_order_id_to_payment_id_lookup.");
        log.Should().Contain("Applying 0011 add_order_list_return_state.");
        log.Should().Contain("Applying 0012 add_customer_summary.");
        log.Should().Contain("Applying 0013 add_inventory_dashboard.");
        log.Should().Contain("Applying 0014 add_order_detail.");
        log.Should().Contain("Applying 0015 add_current_user_roles.");
        log.Should().Contain("Applying 0016 add_events_tenant_id.");
        log.Should().Contain("Applying 0017 add_read_model_tenant_id.");
        log.Should().Contain("Applying 0018 tenant_scoped_sku_uniqueness.");
        log.Should().Contain("Applying 0019 tenant_scoped_command_idempotency.");
        log.Should().Contain("Applying 0020 tenant_scoped_delayed_commands.");
        log.Should().Contain("Applying 0021 create_order_throughput.");
        log.Should().Contain("Applying 0022 add_outbox_event_version.");
        log.Should().Contain("Applying 0023 add_snapshots.");
        log.Should().Contain("Applying 0024 tenant_scoped_order_detail_keys.");
        log.Should().Contain("Applying 0025 tenant_scoped_customer_summary_keys.");
        log.Should().Contain("Applying 0026 tenant_scoped_inventory_dashboard_keys.");
        log.Should().Contain("Applying 0027 tenant_scoped_order_list_keys.");
        log.Should().Contain("Applying 0028 tenant_scoped_order_id_to_payment_id_key.");
        log.Should().Contain("Applying 0029 create_inventory_sku_registry.");
        log.Should().Contain("Applying 0030 widen_customer_lifetime_value.");
        log.Should().Contain("Applying 0031 bind_command_intents.");
        log.Should().Contain("Applying 0032 worker_health.");
        log.Should().Contain("Applied 32 migration(s).");
    }

    [Fact]
    public async Task Re_run_against_already_applied_database_is_a_no_op()
    {
        var connStr = await _fixture.CreateDatabaseAsync();
        var runner = new MigrationRunner(
            EventStorePostgresMigrations.Assembly,
            EventStorePostgresMigrations.ResourcePrefix);
        await runner.RunPendingAsync(
            new MigrationRunnerOptions { ConnectionString = connStr },
            CancellationToken.None);

        var log = new List<string>();

        await runner.RunPendingAsync(
            new MigrationRunnerOptions { ConnectionString = connStr, Log = log.Add },
            CancellationToken.None);

        (await ReadSchemaMigrationsAsync(connStr)).Should().HaveCount(32);
        log.Should().Contain("No pending migrations.");
    }

    [Fact]
    public async Task Concurrent_runners_apply_the_migration_exactly_once()
    {
        var connStr = await _fixture.CreateDatabaseAsync();

        // Hold the advisory lock from a third connection so both runners
        // block on lock acquisition from a known starting state. Without
        // this contention setup, the second runner can finish before the
        // first even reaches pg_advisory_lock, and the serialization
        // assertion below would still pass without ever exercising the
        // lock the test is meant to verify.
        await using var gate = new NpgsqlConnection(connStr);
        await gate.OpenAsync();
        await using (var lockCmd = gate.CreateCommand())
        {
            lockCmd.CommandText = "SELECT pg_advisory_lock(@key)";
            lockCmd.Parameters.AddWithValue("key", MigrationRunner.MigrationAdvisoryLockKey);
            await lockCmd.ExecuteNonQueryAsync();
        }

        var logA = new List<string>();
        var logB = new List<string>();
        var runner = new MigrationRunner(
            EventStorePostgresMigrations.Assembly,
            EventStorePostgresMigrations.ResourcePrefix);
        var taskA = Task.Run(() => runner.RunPendingAsync(
            new MigrationRunnerOptions { ConnectionString = connStr, Log = logA.Add },
            CancellationToken.None));
        var taskB = Task.Run(() => runner.RunPendingAsync(
            new MigrationRunnerOptions { ConnectionString = connStr, Log = logB.Add },
            CancellationToken.None));

        // Poll pg_locks until two sessions are confirmed blocked on the
        // advisory lock. Polling beats Task.Delay because it removes the
        // timing dependency: the test waits only as long as it has to.
        await WaitForBlockedAdvisoryLockWaitersAsync(
            connStr, expected: 2, timeout: TimeSpan.FromSeconds(5));
        (await TableExistsAsync(connStr, "event_store.schema_migrations")).Should().BeFalse();
        taskA.IsCompleted.Should().BeFalse();
        taskB.IsCompleted.Should().BeFalse();

        // Release the gate's lock. Both runners race from a known-blocked
        // state. One acquires, applies 0001, releases. The other acquires
        // next, sees 0001 applied in schema_migrations, exits cleanly.
        await using (var unlockCmd = gate.CreateCommand())
        {
            unlockCmd.CommandText = "SELECT pg_advisory_unlock(@key)";
            unlockCmd.Parameters.AddWithValue("key", MigrationRunner.MigrationAdvisoryLockKey);
            await unlockCmd.ExecuteNonQueryAsync();
        }
        await Task.WhenAll(taskA, taskB);

        (await ReadSchemaMigrationsAsync(connStr)).Should().HaveCount(32);

        // Across the two logs combined: exactly one "Applying 0001..." and
        // exactly one "No pending migrations." One runner applies the whole
        // pending batch (0001 through 0032); the other sees nothing pending.
        // That signature is what the advisory lock produces and nothing else does.
        var combined = logA.Concat(logB).ToList();
        combined.Count(m => m == "Applying 0001 initial_event_store.").Should().Be(1);
        combined.Count(m => m == "No pending migrations.").Should().Be(1);
    }

    [Fact]
    public async Task Checksum_mismatch_throws_with_migration_identity_in_message()
    {
        var connStr = await _fixture.CreateDatabaseAsync();
        var runner = new MigrationRunner(
            EventStorePostgresMigrations.Assembly,
            EventStorePostgresMigrations.ResourcePrefix);
        await runner.RunPendingAsync(
            new MigrationRunnerOptions { ConnectionString = connStr },
            CancellationToken.None);

        const string tamperedChecksum =
            "0000000000000000000000000000000000000000000000000000000000000000";
        await ExecuteAsync(
            connStr,
            "UPDATE event_store.schema_migrations SET checksum = @c WHERE version = 1",
            cmd => cmd.Parameters.AddWithValue("c", tamperedChecksum));

        var act = async () => await runner.RunPendingAsync(
            new MigrationRunnerOptions { ConnectionString = connStr },
            CancellationToken.None);

        var ex = (await act.Should().ThrowAsync<MigrationChecksumMismatchException>()).Which;
        ex.Version.Should().Be(1);
        ex.Name.Should().Be("initial_event_store");
        ex.Stored.Should().Be(tamperedChecksum);
        ex.Computed.Should().MatchRegex("^[0-9a-f]{64}$");
        ex.Message.Should().Contain("0001_initial_event_store");
        ex.Message.Should().Contain(tamperedChecksum);
        ex.Message.Should().Contain(ex.Computed);
    }

    [Fact]
    public async Task Dry_run_reports_pending_without_touching_the_database()
    {
        var connStr = await _fixture.CreateDatabaseAsync();
        var log = new List<string>();
        var runner = new MigrationRunner(
            EventStorePostgresMigrations.Assembly,
            EventStorePostgresMigrations.ResourcePrefix);

        await runner.RunPendingAsync(
            new MigrationRunnerOptions { ConnectionString = connStr, DryRun = true, Log = log.Add },
            CancellationToken.None);

        log.Should().Contain("Dry run: 32 migration(s) pending.");
        log.Should().Contain(m => m.EndsWith("0001 initial_event_store"));
        log.Should().Contain(m => m.EndsWith("0002 add_outbox_global_position"));
        log.Should().Contain(m => m.EndsWith("0003 initial_read_models"));
        log.Should().Contain(m => m.EndsWith("0004 add_order_list_read_model"));
        log.Should().Contain(m => m.EndsWith("0005 add_outbox_notify_trigger"));
        log.Should().Contain(m => m.EndsWith("0006 stream_id_to_text"));
        log.Should().Contain(m => m.EndsWith("0007 add_command_idempotency"));
        log.Should().Contain(m => m.EndsWith("0008 add_delayed_commands"));
        log.Should().Contain(m => m.EndsWith("0009 add_sku_to_inventory_id_lookup"));
        log.Should().Contain(m => m.EndsWith("0010 add_order_id_to_payment_id_lookup"));
        log.Should().Contain(m => m.EndsWith("0011 add_order_list_return_state"));
        log.Should().Contain(m => m.EndsWith("0012 add_customer_summary"));
        log.Should().Contain(m => m.EndsWith("0013 add_inventory_dashboard"));
        log.Should().Contain(m => m.EndsWith("0014 add_order_detail"));
        log.Should().Contain(m => m.EndsWith("0015 add_current_user_roles"));
        log.Should().Contain(m => m.EndsWith("0016 add_events_tenant_id"));
        log.Should().Contain(m => m.EndsWith("0017 add_read_model_tenant_id"));
        log.Should().Contain(m => m.EndsWith("0018 tenant_scoped_sku_uniqueness"));
        log.Should().Contain(m => m.EndsWith("0019 tenant_scoped_command_idempotency"));
        log.Should().Contain(m => m.EndsWith("0020 tenant_scoped_delayed_commands"));
        log.Should().Contain(m => m.EndsWith("0021 create_order_throughput"));
        log.Should().Contain(m => m.EndsWith("0022 add_outbox_event_version"));
        log.Should().Contain(m => m.EndsWith("0023 add_snapshots"));
        log.Should().Contain(m => m.EndsWith("0024 tenant_scoped_order_detail_keys"));
        log.Should().Contain(m => m.EndsWith("0025 tenant_scoped_customer_summary_keys"));
        log.Should().Contain(m => m.EndsWith("0026 tenant_scoped_inventory_dashboard_keys"));
        log.Should().Contain(m => m.EndsWith("0027 tenant_scoped_order_list_keys"));
        log.Should().Contain(m => m.EndsWith("0028 tenant_scoped_order_id_to_payment_id_key"));
        log.Should().Contain(m => m.EndsWith("0029 create_inventory_sku_registry"));
        log.Should().Contain(m => m.EndsWith("0030 widen_customer_lifetime_value"));
        log.Should().Contain(m => m.EndsWith("0031 bind_command_intents"));
        log.Should().Contain(m => m.EndsWith("0032 worker_health"));

        (await TableExistsAsync(connStr, "event_store.events")).Should().BeFalse();
        (await TableExistsAsync(connStr, "event_store.schema_migrations")).Should().BeFalse();
    }

    // Helpers below. AddWithValue is fine here because every parameter is
    // a string or long and the inferred Npgsql types line up with their
    // PG columns. Future tests touching UUID, TIMESTAMPTZ, or JSONB through
    // this helper should prefer explicit NpgsqlParameter { NpgsqlDbType =
    // ... } construction so the inferred type does not surprise the server.

    private static async Task ExecuteAsync(
        string connStr, string sql, Action<NpgsqlCommand>? configure = null)
    {
        await using var connection = new NpgsqlConnection(connStr);
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        configure?.Invoke(cmd);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<bool> TableExistsAsync(string connStr, string qualifiedName)
    {
        await using var connection = new NpgsqlConnection(connStr);
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT to_regclass(@n)::text";
        cmd.Parameters.AddWithValue("n", qualifiedName);
        var result = await cmd.ExecuteScalarAsync();
        return result is not null and not DBNull;
    }

    private static async Task<HashSet<string>> ReadEventStoreConstraintNamesAsync(string connStr)
    {
        await using var connection = new NpgsqlConnection(connStr);
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "SELECT conname FROM pg_constraint " +
            "WHERE connamespace = 'event_store'::regnamespace";
        var names = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(0));
        }
        return names;
    }

    private static async Task<HashSet<string>> ReadEventStoreNonConstraintIndexNamesAsync(string connStr)
    {
        await using var connection = new NpgsqlConnection(connStr);
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "SELECT indexname FROM pg_indexes " +
            "WHERE schemaname = 'event_store' " +
            "AND indexname NOT IN (" +
            "  SELECT conname FROM pg_constraint " +
            "  WHERE connamespace = 'event_store'::regnamespace)";
        var names = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(0));
        }
        return names;
    }

    private static async Task<string> ReadIndexDefAsync(string connStr, string indexName)
    {
        await using var connection = new NpgsqlConnection(connStr);
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "SELECT indexdef FROM pg_indexes " +
            "WHERE schemaname = 'event_store' AND indexname = @n";
        cmd.Parameters.AddWithValue("n", indexName);
        var result = await cmd.ExecuteScalarAsync();
        return (string)result!;
    }

    private static async Task<IReadOnlyList<(int Version, string Name, string Checksum)>>
        ReadSchemaMigrationsAsync(string connStr)
    {
        await using var connection = new NpgsqlConnection(connStr);
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "SELECT version, name, checksum FROM event_store.schema_migrations " +
            "ORDER BY version";
        var rows = new List<(int, string, string)>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetInt32(0), reader.GetString(1), reader.GetString(2)));
        }
        return rows;
    }

    private static async Task WaitForBlockedAdvisoryLockWaitersAsync(
        string connStr, int expected, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            await using var connection = new NpgsqlConnection(connStr);
            await connection.OpenAsync();
            await using var cmd = connection.CreateCommand();
            cmd.CommandText =
                "SELECT count(*) FROM pg_locks " +
                "WHERE locktype = 'advisory' AND NOT granted";
            var actual = (long)(await cmd.ExecuteScalarAsync())!;
            if (actual >= expected) return;
            await Task.Delay(50);
        }
        throw new TimeoutException(
            $"Expected at least {expected} blocked advisory-lock waiters within {timeout}, " +
            "but the deadline expired. The runners likely failed before reaching pg_advisory_lock.");
    }
}
