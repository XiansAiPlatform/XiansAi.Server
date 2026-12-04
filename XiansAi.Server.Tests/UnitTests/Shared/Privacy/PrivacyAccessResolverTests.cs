using Features.AdminApi.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shared.Configuration;
using Shared.Data.Models;
using Shared.Repositories;
using Shared.Services.Privacy;
using Xunit;

namespace Tests.UnitTests.Shared.Privacy;

public class PrivacyAccessResolverTests
{
    private readonly Mock<IUserRepository> _users = new();
    private readonly List<User> _accounts = [];
    private readonly HmacPseudonymiser _pseudonymiser = new(new PrivacyOptions { PseudonymKey = "key-one-0123456789abcdef0123456789" });

    public PrivacyAccessResolverTests()
    {
        _users.Setup(u => u.GetByUserIdAsync(It.IsAny<string>()))
            .ReturnsAsync((string id) => _accounts.SingleOrDefault(a => a.UserId == id));
        _users.Setup(u => u.GetAllByUserEmailAsync(It.IsAny<string>()))
            .ReturnsAsync((string email) => _accounts.Where(a => a.Email == email.ToLowerInvariant()).ToList());
        _users.Setup(u => u.GetByUserIdOrEmailAsync(It.IsAny<string>()))
            .ReturnsAsync((string value) => _accounts.FirstOrDefault(a =>
                a.UserId == value || string.Equals(a.Email, value, StringComparison.OrdinalIgnoreCase)));

        _accounts.Add(Account("alice", "alice@example.com"));
        _accounts.Add(Account("sys", "sys@example.com", sysAdmin: true));
        _accounts.Add(Account("admin", "admin@example.com", roles: [("t1", SystemRoles.TenantAdmin), ("t2", SystemRoles.TenantUser)]));
        _accounts.Add(Account("user", "user@example.com", roles: [("t1", SystemRoles.TenantUser)]));
        _accounts.Add(Account("locked", "locked@example.com", sysAdmin: true, locked: true));
    }

    private static User Account(
        string id, string email, bool sysAdmin = false, bool locked = false, (string Tenant, string Role)[]? roles = null) => new()
    {
        UserId = id,
        Email = email,
        IsSysAdmin = sysAdmin,
        IsLockedOut = locked,
        CreatedAt = new DateTime(2024, 1, 1),
        TenantRoles = (roles ?? []).Select(r => new TenantRole { Tenant = r.Tenant, Roles = [r.Role], IsApproved = true }).ToList()
    };

    private Task<PrivacyAccess> ResolveAsync(string? onBehalfOf, string subjectEmail, params string[] tenants)
    {
        var resolver = new PrivacySubjectResolver(
            _users.Object, Mock.Of<ITenantRepository>(), Mock.Of<IConversationRepository>(), Mock.Of<IAppIntegrationRepository>());
        return new PrivacyAccessResolver(_users.Object, resolver, _pseudonymiser).ResolveAsync(
            onBehalfOf, new PrivacySubjectInput { Kind = PrivacySubjectKind.Email, Value = subjectEmail }, tenants, CancellationToken.None);
    }

    [Theory]
    [InlineData("alice")]
    [InlineData("alice@example.com")]
    public async Task ThePersonThemselves_IsSelf_WithAllTenantsAndTheAccount(string onBehalfOf)
    {
        var access = await ResolveAsync(onBehalfOf, "ALICE@example.com", "t1");

        Assert.Equal(PrivacyAccessOutcome.Allowed, access.Outcome);
        Assert.Equal(PrivacyActorType.Self, access.Requester!.ActorType);
        Assert.Equal("alice", access.Requester.UserId);
        Assert.Equal(_pseudonymiser.Pseudonymise("alice"), access.Requester.UserHash);
        Assert.True(access.Scope!.AllTenants);
        Assert.True(access.Scope.IncludeAccount);
        Assert.Equal(["t1"], access.Scope.TenantIds);
    }

    [Fact]
    public async Task SysAdmin_GetsAllTenantsAndTheAccount()
    {
        var access = await ResolveAsync("sys", "alice@example.com");

        Assert.Equal(PrivacyAccessOutcome.Allowed, access.Outcome);
        Assert.Equal(PrivacyActorType.SysAdmin, access.Requester!.ActorType);
        Assert.True(access.Scope!.AllTenants);
        Assert.True(access.Scope.IncludeAccount);
    }

    [Fact]
    public async Task TenantAdmin_InTheirTenant_GetsThatTenantOnly_AndKeepsTheAccount()
    {
        var access = await ResolveAsync("admin", "alice@example.com", "t1");

        Assert.Equal(PrivacyAccessOutcome.Allowed, access.Outcome);
        Assert.Equal(PrivacyActorType.TenantAdmin, access.Requester!.ActorType);
        Assert.Equal(["t1"], access.Scope!.TenantIds);
        Assert.False(access.Scope.AllTenants);
        Assert.False(access.Scope.IncludeAccount);
    }

    [Theory]
    [InlineData("t2")]           // a member, but not an admin
    [InlineData("t3")]           // not a member
    [InlineData("t1", "t3")]     // one tenant outside
    public async Task TenantAdmin_OutsideTheirTenant_IsForbidden(params string[] tenants)
    {
        var access = await ResolveAsync("admin", "alice@example.com", tenants);

        Assert.Equal(PrivacyAccessOutcome.Forbidden, access.Outcome);
        Assert.Null(access.Requester);
        Assert.Null(access.Scope);
    }

    [Fact]
    public async Task TenantAdmin_WithoutTenants_IsInvalid()
    {
        Assert.Equal(PrivacyAccessOutcome.Invalid, (await ResolveAsync("admin", "alice@example.com")).Outcome);
    }

    [Fact]
    public async Task UnapprovedTenantAdminRole_DoesNotCount()
    {
        _accounts.Find(a => a.UserId == "admin")!.TenantRoles[0].IsApproved = false;

        Assert.Equal(PrivacyAccessOutcome.Forbidden, (await ResolveAsync("admin", "alice@example.com", "t1")).Outcome);
    }

    [Theory]
    [InlineData("user")]      // an ordinary member asking about someone else
    [InlineData("nobody")]    // not a known user
    [InlineData("locked")]    // locked out, even as a system admin
    [InlineData(null)]        // no X-On-Behalf-Of
    [InlineData("  ")]
    public async Task AnyoneElse_IsForbidden(string? onBehalfOf)
    {
        var access = await ResolveAsync(onBehalfOf, "alice@example.com", "t1");

        Assert.Equal(PrivacyAccessOutcome.Forbidden, access.Outcome);
        Assert.False(string.IsNullOrEmpty(access.Reason));
    }

    [Fact]
    public async Task BlankSubject_IsInvalid()
    {
        Assert.Equal(PrivacyAccessOutcome.Invalid, (await ResolveAsync("sys", " ")).Outcome);
    }

    [Theory]
    [InlineData(false, 404)]
    [InlineData(true, 200)]
    public async Task EnabledFilter_Answers404WhilePrivacyIsDisabled(bool enabled, int expected)
    {
        var services = new ServiceCollection().AddSingleton(new PrivacyOptions { Enabled = enabled }).BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };
        var context = new Mock<EndpointFilterInvocationContext>();
        context.SetupGet(c => c.HttpContext).Returns(http);

        var result = await new PrivacyEnabledFilter().InvokeAsync(context.Object, _ => ValueTask.FromResult<object?>(Results.Ok()));

        Assert.Equal(expected, ((IStatusCodeHttpResult)result!).StatusCode);
    }
}
