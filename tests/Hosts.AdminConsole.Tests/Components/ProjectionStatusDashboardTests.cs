using System.Data.Common;
using Bunit;
using EventSourcingCqrs.Domain.Abstractions;
using EventSourcingCqrs.Hosts.AdminConsole.Components.Pages;
using EventSourcingCqrs.Projections.Infrastructure;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EventSourcingCqrs.Hosts.AdminConsole.Tests.Components;

// The /projections page renders the projection-lag read for an operator. It injects the concrete
// ProjectionLagReader (a stable single-implementation owned leaf, injected directly) and calls
// ReadAsync once on render. These specs drive the page through bUnit over stub ports, the sanctioned
// owned-fake idiom: the happy path asserts one row per projection with the positions and last delivery time, and the
// error path asserts the page renders an operator-visible error rather than a blank page or an
// unhandled exception. Authorization is the host fallback gate (ADR 0040), upstream of render, so the
// page carries no denied-state branch.
public class ProjectionStatusDashboardTests : BunitContext
{
    private sealed class HealthSource : IDispatchHealthReader, IScheduleHealthReader, IConsumerProgressReader
    {
        public DispatchHealth Dispatch { get; set; } = new("Test outbox", null, null, null, 0);
        public ScheduleHealth Scheduled { get; set; } = new(0, null, 0);
        public bool Unavailable { get; set; }
        public Task<DispatchHealth> ReadDispatchAsync(ConsumerProgress? checkpoint, CancellationToken ct)
            => Unavailable ? throw new IOException("read failed") : Task.FromResult(Dispatch);
        public Task<ScheduleHealth> ReadScheduleAsync(CancellationToken ct) => Task.FromResult(Scheduled);
        public Task<IReadOnlyList<ConsumerProgress>> ReadProgressAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<ConsumerProgress>>([new("proj-a", 7, DateTimeOffset.UnixEpoch), new("proj-b", 10, null)]);
    }

    private readonly HealthSource _health = new();

    public ProjectionStatusDashboardTests()
    {
        Services.AddSingleton(new WorkerHealthReader(_health, _health, _health, WorkerHealthPolicy.FromSeconds(null), TimeProvider.System));
    }

    [Fact]
    public void A_quarantine_and_a_retry_warn_the_operator_and_refresh_clears_the_notice()
    {
        Services.AddSingleton(new ProjectionLagReader(new StubHead(10), new StubCheckpointStore(new()), new StubRoster("proj-a")));
        _health.Dispatch = new DispatchHealth("Test outbox", 8, DateTimeOffset.UtcNow.AddMinutes(-8), null,
            1, 3, DateTimeOffset.UtcNow.AddMinutes(1));
        _health.Scheduled = new ScheduleHealth(2, DateTimeOffset.UtcNow.AddMinutes(-2), 1);
        var cut = Render<ProjectionStatusDashboard>();

        cut.Find("[data-health]").TextContent.Should().Be("Attention");
        var status = cut.Find(".worker-health").TextContent;
        status.Should().Contain("First pending position 8").And.Contain("3 failed attempts");
        status.Should().Contain("blocked across tenants").And.Contain("exhausted their retries");
        status.Should().Contain("1 event ·").And.Contain("1 command").And.NotContain("1 commands");
        cut.FindAll(".worker-measures dd:first-of-type")[1].TextContent.Should().Be("2");
        cut.FindAll(".worker-measures dd:first-of-type")[2].TextContent.Should().Be("2");
        _health.Dispatch = new("Test outbox", null, null, DateTimeOffset.UtcNow, 0);
        _health.Scheduled = new(0, null, 0);
        cut.Find("button").Click();
        cut.Find("[data-health]").TextContent.Should().Be("Idle");
        cut.FindAll("[role=alert]").Should().BeEmpty();
    }

    [Fact]
    public void A_queue_outage_preserves_the_position_read_and_never_reports_idle()
    {
        Services.AddSingleton(new ProjectionLagReader(new StubHead(10),
            new StubCheckpointStore(new() { ["proj-a"] = 3 }), new StubRoster("proj-a")));
        _health.Unavailable = true;
        var cut = Render<ProjectionStatusDashboard>();
        cut.Find("[role=alert]").TextContent.Should().Contain("Worker health is unavailable");
        cut.FindAll("[data-health]").Should().BeEmpty();
        cut.Find("tbody tr").TextContent.Should().Contain("proj-a").And.Contain("Unavailable");
    }

    [Fact]
    public void Shows_positions_behind_next_to_each_projection_before_the_underlying_positions()
    {
        var reader = new ProjectionLagReader(
            new StubHead(10),
            new StubCheckpointStore(new() { ["proj-a"] = 7, ["proj-b"] = 10 }),
            new StubRoster("proj-a", "proj-b"));
        Services.AddSingleton(reader);

        var cut = Render<ProjectionStatusDashboard>();

        cut.FindAll("thead th").Select(th => th.TextContent.Trim())
            .Should().Equal("Projection", "Positions Behind", "Head", "Checkpoint", "Last success (UTC)");
        cut.Find("[data-health]").TextContent.Should().Be("Idle");
        cut.FindAll("tbody tr").Should().HaveCount(2);
        var firstRow = cut.FindAll("tbody tr")[0].QuerySelectorAll("td")
            .Select(td => td.TextContent.Trim());
        firstRow.Should().Equal("proj-a", "3", "10", "7", DateTime.UnixEpoch.ToString("dd MMM yyyy, HH:mm:ss"));
        var secondRow = cut.FindAll("tbody tr")[1].QuerySelectorAll("td")
            .Select(td => td.TextContent.Trim());
        secondRow.Should().Equal("proj-b", "0", "10", "10", "No record");
    }

    [Fact]
    public void Renders_an_error_state_when_the_lag_read_throws()
    {
        var reader = new ProjectionLagReader(
            new ThrowingHead(),
            new StubCheckpointStore(new()),
            new StubRoster("proj-a"));
        Services.AddSingleton(reader);

        var cut = Render<ProjectionStatusDashboard>();

        cut.Markup.Should().Contain("Unable to load projection status");
        cut.FindAll("tbody tr").Should().BeEmpty();
    }

    private sealed class StubHead(long head) : IEventStoreHeadPosition
    {
        public Task<long> GetHeadPositionAsync(CancellationToken ct) => Task.FromResult(head);
    }

    private sealed class ThrowingHead : IEventStoreHeadPosition
    {
        public Task<long> GetHeadPositionAsync(CancellationToken ct) =>
            throw new InvalidOperationException("head read failed");
    }

    private sealed class StubCheckpointStore(Dictionary<string, long> positions) : ICheckpointStore
    {
        public Task<long> GetPositionAsync(string projectionName, CancellationToken ct) =>
            Task.FromResult(positions.TryGetValue(projectionName, out var position) ? position : 0);

        public Task<long> GetPositionAsync(
            string projectionName, DbTransaction transaction, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task AdvanceAsync(
            string projectionName, long position, DbTransaction transaction, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task AdvanceAsync(string projectionName, long position, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class StubRoster(params string[] names) : IProjectionRoster
    {
        public IReadOnlyCollection<string> Names { get; } = names;
    }
}
