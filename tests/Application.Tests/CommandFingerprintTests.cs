using EventSourcingCqrs.Application.Commands.Sales;
using EventSourcingCqrs.Application.Pipelines;
using EventSourcingCqrs.Application.Tests.TestKit;
using EventSourcingCqrs.Domain.Abstractions;
using EventSourcingCqrs.Domain.SharedKernel;
using FluentAssertions;
using Xunit;

namespace EventSourcingCqrs.Application.Tests;

public class CommandFingerprintTests
{
    private static readonly Guid Actor = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");

    private static StubCommandContext Request() => new()
    {
        ActorId = Actor, AuthorizationMode = DispatchAuthorizationMode.AuthenticatedUser,
        CorrelationId = Guid.NewGuid(), CausationCommandId = Guid.NewGuid(),
    };

    [Fact]
    public void Persisted_format_is_stable_across_transport_and_decimal_representation_changes()
    {
        var command = new AddOrderLine(Guid.Empty, Actor, "Book", 2, new Money(4.20m, Currency.USD));
        var value = CommandFingerprint.Create(command, Request());
        value.Should().Be("v1:D85EDCD3FE0C9F7B7A0CC1870A09958B11AED8D8A4F403CE7430984ED0699DE3");
        CommandFingerprint.Create(command with { UnitPrice = new Money(4.2000m, Currency.USD) }, Request())
            .Should().Be(value);
        CommandFingerprint.Create(command with { UnitPrice = new Money(4.21m, Currency.USD) }, Request())
            .Should().NotBe(value);
        CommandFingerprint.Create(command with { UnitPrice = new Money(4.20m, Currency.EUR) }, Request())
            .Should().NotBe(value);
        CommandFingerprint.Create(command with { LineId = Guid.NewGuid() }, Request()).Should().NotBe(value);
        CommandFingerprint.Create(command, new StubCommandContext { ActorId = Actor }).Should().NotBe(value);
    }

    [Fact]
    public void Effective_actor_replaces_ignored_body_identity_only_on_authorized_dispatch()
    {
        var original = new CancelOrder(Guid.NewGuid(), "return", Guid.NewGuid());
        var changed = original with { IssuedByUserId = Guid.NewGuid() };
        CommandFingerprint.Create(original, Request()).Should().Be(CommandFingerprint.Create(changed, Request()));
        var bare = new StubCommandContext();
        CommandFingerprint.Create(original, bare).Should().NotBe(CommandFingerprint.Create(changed, bare));
    }
}
