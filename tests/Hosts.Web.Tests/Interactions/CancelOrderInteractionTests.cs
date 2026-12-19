using Bunit;
using EventSourcingCqrs.Application;
using EventSourcingCqrs.Application.Commands.Sales;
using EventSourcingCqrs.Hosts.Web;
using EventSourcingCqrs.Hosts.Web.Components;
using EventSourcingCqrs.Hosts.Web.Tests.TestDoubles;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EventSourcingCqrs.Hosts.Web.Tests.Interactions;

public class CancelOrderInteractionTests : BunitContext
{
    private readonly StubApiClient stubApiClient = new();

    public CancelOrderInteractionTests()
    {
        Services.AddSingleton<IApiClient>(stubApiClient);
    }

    private static void ConfirmCancellation(IRenderedComponent<CancelOrderButton> cut)
    {
        cut.Find("button").Click();
        cut.Find("#cancellation-reason").Input("  Customer requested a later delivery  ");
        cut.Find("[data-confirm-cancel]").Click();
    }

    [Fact]
    public void Opening_the_dialog_or_keeping_the_order_does_not_cancel_it()
    {
        var cut = Render<CancelOrderButton>(p => p
            .Add(x => x.OrderId, Guid.NewGuid())
            .Add(x => x.OnDispatched, () => Task.CompletedTask));

        cut.Find("button").Click();
        cut.Find("#cancellation-reason").Input("   ");
        cut.Find("[data-confirm-cancel]").HasAttribute("disabled").Should().BeTrue();
        cut.Find("#cancellation-reason").Input("Changed my mind");
        cut.Find("[data-dismiss]").Click();

        cut.FindAll("dialog").Should().BeEmpty();
        stubApiClient.CapturedCommands.Should().BeEmpty();
        cut.Find("button").Click();
        cut.Find("[data-confirm-cancel]").HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public void Confirming_cancel_dispatches_CancelOrder_with_route_OrderId()
    {
        var orderId = Guid.NewGuid();
        stubApiClient.EnqueueCommandResult(typeof(CancelOrder),
            new CommandAcceptedResponse(DateTime.UtcNow));

        var cut = Render<CancelOrderButton>(p => p
            .Add(x => x.OrderId, orderId)
            .Add(x => x.OnDispatched, () => Task.CompletedTask));

        ConfirmCancellation(cut);

        var captured = stubApiClient.CapturedCommands.Should().ContainSingle().Subject;
        var command = captured.Command.Should().BeOfType<CancelOrder>().Which;
        command.OrderId.Should().Be(orderId);
        command.Reason.Should().Be("Customer requested a later delivery");
    }

    [Fact]
    public void Confirming_cancel_passes_idempotency_key()
    {
        stubApiClient.EnqueueCommandResult(typeof(CancelOrder),
            new CommandAcceptedResponse(DateTime.UtcNow));

        var cut = Render<CancelOrderButton>(p => p
            .Add(x => x.OrderId, Guid.NewGuid())
            .Add(x => x.OnDispatched, () => Task.CompletedTask));

        ConfirmCancellation(cut);

        stubApiClient.CapturedCommands.Should().ContainSingle()
            .Which.IdempotencyKey.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void Confirming_cancel_transitions_to_pending_state()
    {
        stubApiClient.EnqueueCommandResult(typeof(CancelOrder),
            new CommandAcceptedResponse(DateTime.UtcNow));

        var cut = Render<CancelOrderButton>(p => p
            .Add(x => x.OrderId, Guid.NewGuid())
            .Add(x => x.OnDispatched, () => Task.CompletedTask));

        ConfirmCancellation(cut);

        cut.Markup.Should().Contain("Cancelling...");
    }

    [Fact]
    public void Confirming_cancel_invokes_OnDispatched_callback_on_success()
    {
        stubApiClient.EnqueueCommandResult(typeof(CancelOrder),
            new CommandAcceptedResponse(DateTime.UtcNow));

        var callbackFired = false;
        var cut = Render<CancelOrderButton>(p => p
            .Add(x => x.OrderId, Guid.NewGuid())
            .Add(x => x.OnDispatched, () =>
            {
                callbackFired = true;
                return Task.CompletedTask;
            }));

        ConfirmCancellation(cut);

        callbackFired.Should().BeTrue();
    }

    [Fact]
    public void Validation_failure_surfaces_validation_message()
    {
        stubApiClient.SeedCommandFailure<CancelOrder>(new ApiValidationException(
            new Dictionary<string, IReadOnlyList<string>>
            {
                ["Reason"] = new[] { "Reason is required" },
            }));

        var cut = Render<CancelOrderButton>(p => p
            .Add(x => x.OrderId, Guid.NewGuid())
            .Add(x => x.OnDispatched, () => Task.CompletedTask));

        ConfirmCancellation(cut);

        cut.Markup.Should().Contain("Cancel failed");
        cut.Markup.Should().Contain("Reason is required");
    }

    [Fact]
    public void BusinessRule_failure_surfaces_business_message()
    {
        stubApiClient.SeedCommandFailure<CancelOrder>(new ApiBusinessRuleException(
            "ORDER_ALREADY_SHIPPED", "The order has already shipped and cannot be cancelled."));

        var cut = Render<CancelOrderButton>(p => p
            .Add(x => x.OrderId, Guid.NewGuid())
            .Add(x => x.OnDispatched, () => Task.CompletedTask));

        ConfirmCancellation(cut);

        cut.Markup.Should().Contain("Cancel failed");
        cut.Markup.Should().Contain("already shipped");
    }

    [Fact]
    public void Concurrency_failure_surfaces_refresh_message()
    {
        stubApiClient.SeedCommandFailure<CancelOrder>(new ApiConcurrencyException(5));

        var cut = Render<CancelOrderButton>(p => p
            .Add(x => x.OrderId, Guid.NewGuid())
            .Add(x => x.OnDispatched, () => Task.CompletedTask));

        ConfirmCancellation(cut);

        cut.Markup.Should().Contain("Cancel failed");
        cut.Markup.Should().Contain("Refresh");
    }

    [Fact]
    public void Infrastructure_failure_surfaces_generic_message()
    {
        stubApiClient.SeedCommandFailure<CancelOrder>(
            new ApiInfrastructureException("Connection refused", statusCode: 500));

        var cut = Render<CancelOrderButton>(p => p
            .Add(x => x.OrderId, Guid.NewGuid())
            .Add(x => x.OnDispatched, () => Task.CompletedTask));

        ConfirmCancellation(cut);

        cut.Markup.Should().Contain("Cancel failed");
        cut.Markup.Should().Contain("Something went wrong");
    }

    [Fact]
    public void Validation_failure_with_only_a_server_message_surfaces_that_message()
    {
        // A pre-dispatch endpoint 400 (a missing header, an unknown type, a
        // malformed payload) carries a structured code and message but no field
        // errors. The button renders the server's message rather than the generic
        // fallback it shows when neither field errors nor a server message exist.
        stubApiClient.SeedCommandFailure<CancelOrder>(new ApiValidationException(
            new Dictionary<string, IReadOnlyList<string>>(),
            "MISSING_IDEMPOTENCY_KEY",
            "The Idempotency-Key header is required."));

        var cut = Render<CancelOrderButton>(p => p
            .Add(x => x.OrderId, Guid.NewGuid())
            .Add(x => x.OnDispatched, () => Task.CompletedTask));

        ConfirmCancellation(cut);

        cut.Markup.Should().Contain("Cancel failed");
        cut.Markup.Should().Contain("The Idempotency-Key header is required.");
    }
}
