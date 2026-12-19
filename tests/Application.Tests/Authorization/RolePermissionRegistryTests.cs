using EventSourcingCqrs.Application.Authorization;
using EventSourcingCqrs.Domain.Abstractions;
using FluentAssertions;
using Xunit;

namespace EventSourcingCqrs.Application.Tests.Authorization;

public class RolePermissionRegistryTests
{
    [Fact]
    public void The_shipped_default_policy_validates_clean()
    {
        var construct = () => new RolePermissionRegistry(RolePermissionPolicy.Default);

        construct.Should().NotThrow();
    }

    [Fact]
    public void Changing_the_source_collections_cannot_change_a_validated_policy()
    {
        var grants = new HashSet<Permission> { Permission.ViewOrder };
        var policy = RolePermissionPolicy.Default.ToDictionary();
        policy[Role.Customer] = grants;
        var registry = new RolePermissionRegistry(policy);
        grants.Add(Permission.RefundPayment);
        policy[Role.Support] = grants;

        registry.PermissionsFor(Role.Customer).Should().BeEquivalentTo([Permission.ViewOrder]);
        registry.PermissionsFor(Role.Support).Should().NotContain(Permission.RefundPayment);
        (registry.PermissionsFor(Role.Customer) is ICollection<Permission> { IsReadOnly: false })
            .Should().BeFalse();
    }

    [Fact]
    public void Default_role_and_permission_collections_cannot_be_modified_by_consumers()
    {
        (RolePermissionPolicy.Default is IDictionary<Role, IReadOnlySet<Permission>> { IsReadOnly: false })
            .Should().BeFalse();
        foreach (var grants in RolePermissionPolicy.Default.Values)
            (grants is ICollection<Permission> { IsReadOnly: false }).Should().BeFalse();
    }

    [Fact]
    public void An_unknown_role_cannot_supply_unvalidated_permissions()
    {
        var policy = RolePermissionPolicy.Default.ToDictionary();
        policy[(Role)999] = new HashSet<Permission> { Permission.ViewOrder };
        var construct = () => new RolePermissionRegistry(policy);
        construct.Should().Throw<RolePermissionPolicyException>();
    }

    [Fact]
    public void A_policy_missing_a_role_entry_throws_at_construction()
    {
        var incomplete = new Dictionary<Role, IReadOnlySet<Permission>>
        {
            [Role.Customer] = new HashSet<Permission> { Permission.ViewOrder },
            [Role.Support] = new HashSet<Permission> { Permission.ViewOrder },
            [Role.Admin] = new HashSet<Permission>(Enum.GetValues<Permission>()),
            // Role.System deliberately omitted.
        };

        var construct = () => new RolePermissionRegistry(incomplete);

        construct.Should().Throw<RolePermissionPolicyException>()
            .WithMessage("*System*");
    }

    [Fact]
    public void A_policy_granting_an_undefined_permission_throws_at_construction()
    {
        var malformed = new Dictionary<Role, IReadOnlySet<Permission>>
        {
            [Role.Customer] = new HashSet<Permission> { (Permission)9999 },
            [Role.Support] = new HashSet<Permission> { Permission.ViewOrder },
            [Role.Admin] = new HashSet<Permission>(Enum.GetValues<Permission>()),
            [Role.System] = new HashSet<Permission> { Permission.ReserveInventory },
        };

        var construct = () => new RolePermissionRegistry(malformed);

        construct.Should().Throw<RolePermissionPolicyException>()
            .WithMessage("*undefined permission*");
    }

    [Fact]
    public void PermissionsFor_returns_the_roles_configured_set()
    {
        var registry = new RolePermissionRegistry(RolePermissionPolicy.Default);

        registry.PermissionsFor(Role.Customer).Should().Contain(Permission.PlaceOrder);
        registry.PermissionsFor(Role.Customer).Should().NotContain(Permission.RefundPayment);
    }

    [Fact]
    public void Admin_holds_every_permission()
    {
        var registry = new RolePermissionRegistry(RolePermissionPolicy.Default);

        registry.PermissionsFor(Role.Admin).Should().BeEquivalentTo(Enum.GetValues<Permission>());
    }
}
