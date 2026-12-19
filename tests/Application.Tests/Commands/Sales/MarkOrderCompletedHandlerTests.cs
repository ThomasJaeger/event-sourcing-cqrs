using EventSourcingCqrs.Application.Commands.Sales;
using EventSourcingCqrs.Application.Tests.TestKit;
using EventSourcingCqrs.Domain.Abstractions;
using EventSourcingCqrs.Domain.Sales;
using FluentAssertions;
using Xunit;

namespace EventSourcingCqrs.Application.Tests.Commands.Sales;

public sealed class MarkOrderCompletedHandlerTests
{
    [Fact]
    public async Task HandleAsync_completes_a_placed_order()
    {
        var fixture = new OrderTestFixture();
        await fixture.SeedPlacedAsync();
        var handler = new MarkOrderCompletedHandler(fixture.Repository, fixture.Accessor);

        await handler.HandleAsync(
            new MarkOrderCompleted(OrderTestFixture.OrderId),
            CancellationToken.None);

        var loaded = await fixture.LoadAsync();
        loaded!.Status.Should().Be(OrderStatus.Completed);
    }

    [Fact]
    public async Task Delivery_can_finish_after_an_operator_already_completed_the_order()
    {
        var fixture = new OrderTestFixture();
        await fixture.SeedPlacedAsync();
        var handler = new MarkOrderCompletedHandler(fixture.Repository, fixture.Accessor);
        var command = new MarkOrderCompleted(OrderTestFixture.OrderId);
        fixture.Accessor.Current = new StubCommandContext
        {
            AuthorizationMode = DispatchAuthorizationMode.AuthenticatedUser,
            Roles = [Role.Admin],
        };
        await handler.HandleAsync(command, default);
        var version = (await fixture.LoadAsync())!.Version;

        Func<Task> repeat = () => handler.HandleAsync(command, default);
        await repeat.Should().ThrowAsync<DomainException>();
        fixture.Accessor.Current = new StubCommandContext
        {
            AuthorizationMode = DispatchAuthorizationMode.SystemActor,
            Roles = [Role.System],
        };
        await repeat();

        (await fixture.LoadAsync())!.Version.Should().Be(version);
    }

    [Fact]
    public async Task HandleAsync_throws_AggregateNotFoundException_when_the_order_does_not_exist()
    {
        var fixture = new OrderTestFixture();
        var handler = new MarkOrderCompletedHandler(fixture.Repository, fixture.Accessor);

        var act = () => handler.HandleAsync(
            new MarkOrderCompleted(OrderTestFixture.UnknownId),
            CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<AggregateNotFoundException>()).Which;
        thrown.AggregateId.Should().Be(OrderTestFixture.UnknownId);
    }
}
