using EventSourcingCqrs.Application;
using EventSourcingCqrs.Application.Pipelines;
using EventSourcingCqrs.Application.Tests.TestKit;
using EventSourcingCqrs.Domain.Abstractions;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace EventSourcingCqrs.Application.Tests;

// LoggingCommandBehavior is exercised directly here rather than through the
// CommandBus, because the bus pushes its own CommandContext onto the accessor
// before the pipeline runs. Testing the behavior's accessor read in isolation
// verifies its contract without depending on bus mechanics.
public sealed class LoggingBehaviorTests
{
    [Fact]
    public async Task LoggingCommandBehavior_logs_success_with_correlation_id_from_accessor()
    {
        var correlationId = Guid.Parse("44444444-4444-4444-4444-444444444444");
        var accessor = new StubCommandContextAccessor
        {
            Current = new StubCommandContext { CorrelationId = correlationId }
        };
        var logger = new RecordingLogger<LoggingCommandBehavior<DoThing>>();
        var behavior = new LoggingCommandBehavior<DoThing>(logger, accessor);

        await behavior.HandleAsync(new DoThing(), () => Task.CompletedTask, CancellationToken.None);

        logger.Entries.Should().ContainSingle();
        var entry = logger.Entries[0];
        entry.Level.Should().Be(LogLevel.Information);
        entry.Message.Should().Contain("DoThing").And.Contain(correlationId.ToString());
        entry.Exception.Should().BeNull();
    }

    [Fact]
    public async Task A_version_conflict_is_a_correlated_outcome_without_an_error_stack()
    {
        var context = new StubCommandContext { CorrelationId = Guid.NewGuid() };
        var logger = new RecordingLogger<LoggingCommandBehavior<DoThing>>();
        var behavior = new LoggingCommandBehavior<DoThing>(
            logger, new StubCommandContextAccessor { Current = context });
        var conflict = new ConcurrencyException(StreamId.Parse($"order:{Guid.NewGuid():N}"), 17);

        Func<Task> act = () => behavior.HandleAsync(new DoThing(), () => Task.FromException(conflict), default);

        (await act.Should().ThrowAsync<ConcurrencyException>()).Which.Should().BeSameAs(conflict);
        var log = logger.Entries.Should().ContainSingle().Which;
        log.Level.Should().Be(LogLevel.Information);
        log.Exception.Should().BeNull();
        log.Message.Should().Contain("DoThing").And.Contain("conflict").And.Contain("17")
            .And.Contain(context.CorrelationId.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_a_caller_requested_cancellation_is_a_normal_dispatch_outcome(bool cancelled)
    {
        var token = new CancellationToken(cancelled);
        var exception = new OperationCanceledException(token);
        var commands = new RecordingLogger<LoggingCommandBehavior<DoThing>>();
        var queries = new RecordingLogger<LoggingQueryBehavior<Echo, string>>();
        var command = new LoggingCommandBehavior<DoThing>(commands, new StubCommandContextAccessor());
        var query = new LoggingQueryBehavior<Echo, string>(queries);
        Func<Task> send = () => command.HandleAsync(new DoThing(), () => Task.FromException(exception), token);
        Func<Task> ask = () => query.HandleAsync(new Echo("private"), () => Task.FromException<string>(exception), token);

        (await send.Should().ThrowAsync<OperationCanceledException>()).Which.Should().BeSameAs(exception);
        (await ask.Should().ThrowAsync<OperationCanceledException>()).Which.Should().BeSameAs(exception);

        var level = cancelled ? LogLevel.Information : LogLevel.Error;
        var commandLog = commands.Entries.Should().ContainSingle().Which;
        var queryLog = queries.Entries.Should().ContainSingle().Which;
        commandLog.Level.Should().Be(level);
        queryLog.Level.Should().Be(level);
        commandLog.Exception.Should().BeSameAs(cancelled ? null : exception);
        queryLog.Exception.Should().BeSameAs(cancelled ? null : exception);
        queryLog.Message.Should().NotContain("private");
    }

    [Fact]
    public async Task LoggingCommandBehavior_logs_failure_and_rethrows_when_next_throws()
    {
        var accessor = new StubCommandContextAccessor { Current = new StubCommandContext() };
        var logger = new RecordingLogger<LoggingCommandBehavior<DoThing>>();
        var behavior = new LoggingCommandBehavior<DoThing>(logger, accessor);
        var thrown = new InvalidOperationException("boom");

        var act = () => behavior.HandleAsync(new DoThing(), () => Task.FromException(thrown), CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(thrown);
        logger.Entries.Should().ContainSingle();
        var entry = logger.Entries[0];
        entry.Level.Should().Be(LogLevel.Error);
        entry.Exception.Should().BeSameAs(thrown);
    }

    [Fact]
    public async Task LoggingCommandBehavior_falls_back_to_empty_correlation_id_when_accessor_unpopulated()
    {
        var accessor = new StubCommandContextAccessor { Current = null };
        var logger = new RecordingLogger<LoggingCommandBehavior<DoThing>>();
        var behavior = new LoggingCommandBehavior<DoThing>(logger, accessor);

        await behavior.HandleAsync(new DoThing(), () => Task.CompletedTask, CancellationToken.None);

        logger.Entries.Should().ContainSingle();
        logger.Entries[0].Message.Should().Contain(Guid.Empty.ToString());
    }

    [Fact]
    public async Task LoggingQueryBehavior_logs_success_with_query_type_and_duration()
    {
        var logger = new RecordingLogger<LoggingQueryBehavior<Echo, string>>();
        var behavior = new LoggingQueryBehavior<Echo, string>(logger);

        var result = await behavior.HandleAsync(new Echo("hi"), () => Task.FromResult("hi"), CancellationToken.None);

        result.Should().Be("hi");
        logger.Entries.Should().ContainSingle();
        logger.Entries[0].Level.Should().Be(LogLevel.Information);
        logger.Entries[0].Message.Should().Contain("Echo");
    }

    private sealed record DoThing : ICommand;

    private sealed record Echo(string Payload) : IQuery<string>;
}
