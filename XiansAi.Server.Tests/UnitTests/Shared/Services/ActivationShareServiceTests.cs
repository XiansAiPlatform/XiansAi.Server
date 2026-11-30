using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shared.Auth;
using Shared.Data.Models;
using Shared.Repositories;
using Shared.Services;
using Shared.Utils.Services;
using Xunit;

namespace Tests.UnitTests.Shared.Services;

/// <summary>
/// Unit tests for ActivationShareService (#179). Repositories and encryption are mocked.
/// </summary>
public class ActivationShareServiceTests
{
    private const string TenantId = "tenant-a";
    private const string OtherTenant = "tenant-b";
    private const string ActivationId = "act-1";
    private const string AgentName = "Helper";
    private const string ActivationName = "support";
    private const string Visitor = "visitor@example.com";

    private readonly Mock<IActivationRepository> _activations = new();
    private readonly Mock<IUserRepository> _users = new();
    private readonly Mock<IAgentRepository> _agents = new();
    private readonly Mock<ISecureEncryptionService> _encryption = new();
    private readonly ActivationShareService _service;
    private readonly AgentActivation _activation;

    public ActivationShareServiceTests()
    {
        _activation = Activation(TenantId, active: true);
        _activations.Setup(x => x.GetByIdAsync(ActivationId)).ReturnsAsync(() => _activation);
        _activations.Setup(x => x.UpdateShareAsync(ActivationId, TenantId, It.IsAny<ActivationShare>()))
            .ReturnsAsync(true);
        _activations.Setup(x => x.GetBySecretHashAsync(It.IsAny<string>(), It.IsAny<string?>()))
            .ReturnsAsync((string hash, string? _) => _activation.Share?.SecretHash == hash ? _activation : null);
        _encryption.Setup(x => x.Encrypt(It.IsAny<string>(), It.IsAny<string>())).Returns((string s, string _) => "enc:" + s);
        _encryption.Setup(x => x.Decrypt(It.IsAny<string>(), It.IsAny<string>())).Returns((string s, string _) => s[4..]);

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["EncryptionKeys:BaseSecret"] = "base-secret-for-tests" })
            .Build();

        _service = new ActivationShareService(
            _activations.Object,
            _users.Object,
            _agents.Object,
            _encryption.Object,
            Mock.Of<IWebhookEventPublisher>(),
            Mock.Of<IAuditLogService>(),
            configuration,
            NullLogger<ActivationShareService>.Instance);
    }

    private static AgentActivation Activation(string tenantId, bool active) => new()
    {
        Id = ActivationId,
        Name = ActivationName,
        AgentName = AgentName,
        CreatedBy = "owner",
        TenantId = tenantId,
        Active = active
    };

    private async Task<string> EnableAsync(string audience = ActivationShareAudience.SignedIn, params string[] domains)
    {
        var result = await _service.UpdateAsync(TenantId, ActivationId,
            new ActivationShareUpdate { Audience = audience, Domains = domains.ToList(), Enabled = true }, "owner");
        Assert.True(result.IsSuccess, result.ErrorMessage);
        return result.Data!.Secret!;
    }

    private static User UserWithRole(string tenant, string role, bool approved = true) => new()
    {
        UserId = "user-1",
        Email = Visitor,
        TenantRoles = [new TenantRole { Tenant = tenant, Roles = [role], IsApproved = approved }]
    };

    [Fact]
    public async Task Enabling_IssuesSecret_StoresOnlyHashAndCiphertext()
    {
        var secret = await EnableAsync();

        Assert.False(string.IsNullOrEmpty(secret));
        Assert.Equal(ActivationShareService.HashSecret(secret), _activation.Share!.SecretHash);
        Assert.NotEqual(secret, _activation.Share.EncryptedSecret);
        Assert.Equal("owner", _activation.Share.UpdatedBy);
    }

    [Fact]
    public async Task TurningOff_ClearsSecret_AndOldLinkStopsResolving()
    {
        var secret = await EnableAsync();

        var off = await _service.UpdateAsync(TenantId, ActivationId,
            new ActivationShareUpdate { Audience = ActivationShareAudience.SignedIn, Enabled = false }, "owner");

        Assert.True(off.IsSuccess);
        Assert.Null(off.Data!.Secret);
        Assert.Null(_activation.Share!.SecretHash);
        Assert.False((await _service.ResolveAsync(secret, Visitor, null)).IsSuccess);
    }

    [Fact]
    public async Task Reset_ReplacesSecret_AndOldSecretIsDenied()
    {
        var oldSecret = await EnableAsync();

        var reset = await _service.ResetAsync(TenantId, ActivationId, "owner");

        Assert.True(reset.IsSuccess);
        Assert.NotEqual(oldSecret, reset.Data!.Secret);
        Assert.Equal(StatusCode.Forbidden, (await _service.ResolveAsync(oldSecret, Visitor, null)).StatusCode);
        Assert.True((await _service.ResolveAsync(reset.Data.Secret!, Visitor, null)).IsSuccess);
    }

    [Fact]
    public async Task Reset_WhenSharingIsOff_IsRejected()
    {
        var result = await _service.ResetAsync(TenantId, ActivationId, "owner");
        Assert.Equal(StatusCode.BadRequest, result.StatusCode);
    }

    [Fact]
    public async Task Write_ForActivationInAnotherTenant_IsNotFound()
    {
        var result = await _service.UpdateAsync(OtherTenant, ActivationId,
            new ActivationShareUpdate { Audience = ActivationShareAudience.SignedIn, Enabled = true }, "owner");

        Assert.Equal(StatusCode.NotFound, result.StatusCode);
        _activations.Verify(x => x.UpdateShareAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ActivationShare>()), Times.Never);
    }

    [Theory]
    [InlineData("not-an-audience")]
    [InlineData(null)]
    public async Task Update_WithUnknownAudience_IsBadRequest(string? audience)
    {
        var result = await _service.UpdateAsync(TenantId, ActivationId,
            new ActivationShareUpdate { Audience = audience, Enabled = true }, "owner");
        Assert.Equal(StatusCode.BadRequest, result.StatusCode);
    }

    [Fact]
    public async Task EmailDomainAudience_WithoutDomains_IsBadRequest()
    {
        var result = await _service.UpdateAsync(TenantId, ActivationId,
            new ActivationShareUpdate { Audience = ActivationShareAudience.EmailDomain, Enabled = true }, "owner");
        Assert.Equal(StatusCode.BadRequest, result.StatusCode);
    }

    [Fact]
    public async Task Resolve_ReturnsTenantAgentActivationAndActive()
    {
        var secret = await EnableAsync();

        var result = await _service.ResolveAsync(secret, Visitor, null);

        Assert.True(result.IsSuccess);
        Assert.Equal(new ActivationShareResolution(TenantId, AgentName, ActivationName, true), result.Data);
    }

    [Fact]
    public async Task Resolve_ForInactiveActivation_ReportsInactive()
    {
        var secret = await EnableAsync();
        _activation.Active = false;

        var result = await _service.ResolveAsync(secret, Visitor, null);

        Assert.True(result.IsSuccess);
        Assert.False(result.Data!.Active);
    }

    [Fact]
    public async Task Resolve_ScopedToAnotherTenant_IsDeniedWithNoData()
    {
        var secret = await EnableAsync();

        var result = await _service.ResolveAsync(secret, Visitor, OtherTenant);

        Assert.Equal(StatusCode.Forbidden, result.StatusCode);
        Assert.Null(result.Data);
    }

    [Theory]
    [InlineData("")]
    [InlineData("unknown-secret")]
    public async Task Resolve_UnknownSecret_IsDenied(string secret)
    {
        await EnableAsync();
        Assert.Equal(StatusCode.Forbidden, (await _service.ResolveAsync(secret, Visitor, null)).StatusCode);
    }

    [Theory]
    [InlineData("someone@example.com", true)]
    [InlineData("someone@EXAMPLE.com", true)]
    [InlineData("someone@other.com", false)]
    [InlineData("someone@sub.example.com", false)]
    public async Task EmailDomainAudience_MatchesExactDomainOnly(string visitor, bool admitted)
    {
        var secret = await EnableAsync(ActivationShareAudience.EmailDomain, "@Example.com");
        Assert.Equal(admitted, (await _service.ResolveAsync(secret, visitor, null)).IsSuccess);
    }

    [Theory]
    [InlineData(SystemRoles.TenantParticipant, TenantId, true, true)]
    [InlineData(SystemRoles.TenantAdmin, TenantId, true, true)]
    [InlineData(SystemRoles.TenantParticipant, TenantId, false, false)]
    [InlineData(SystemRoles.TenantParticipant, OtherTenant, true, false)]
    public async Task ExistingAccessAudience_RequiresApprovedRoleInTenant(string role, string tenant, bool approved, bool admitted)
    {
        var secret = await EnableAsync(ActivationShareAudience.ExistingAccess);
        _users.Setup(x => x.GetByUserIdOrEmailAsync(Visitor)).ReturnsAsync(UserWithRole(tenant, role, approved));

        Assert.Equal(admitted, (await _service.ResolveAsync(secret, Visitor, null)).IsSuccess);
    }

    [Theory]
    [InlineData("read", "user-1")]
    [InlineData("write", "user-1")]
    [InlineData("owner", "user-1")]
    [InlineData("read", Visitor)]
    public async Task ExistingAccessAudience_AdmitsUserOnAgentAccessList(string list, string entry)
    {
        var secret = await EnableAsync(ActivationShareAudience.ExistingAccess);
        _users.Setup(x => x.GetByUserIdOrEmailAsync(Visitor)).ReturnsAsync(new User { UserId = "user-1", Email = Visitor });
        _agents.Setup(x => x.GetByNameInternalAsync(AgentName, TenantId)).ReturnsAsync(new Agent
        {
            Id = "agent-1",
            Name = AgentName,
            Tenant = TenantId,
            CreatedBy = "owner",
            ReadAccess = list == "read" ? [entry] : [],
            WriteAccess = list == "write" ? [entry] : [],
            OwnerAccess = list == "owner" ? [entry] : []
        });

        Assert.True((await _service.ResolveAsync(secret, Visitor, null)).IsSuccess);
    }

    [Fact]
    public async Task ExistingAccessAudience_DeniesUserOnNoAgentAccessList()
    {
        var secret = await EnableAsync(ActivationShareAudience.ExistingAccess);
        _users.Setup(x => x.GetByUserIdOrEmailAsync(Visitor)).ReturnsAsync(new User { UserId = "user-1", Email = Visitor });
        _agents.Setup(x => x.GetByNameInternalAsync(AgentName, TenantId)).ReturnsAsync(new Agent
        {
            Id = "agent-1",
            Name = AgentName,
            Tenant = TenantId,
            CreatedBy = "owner",
            ReadAccess = ["someone-else"]
        });

        Assert.False((await _service.ResolveAsync(secret, Visitor, null)).IsSuccess);
    }

    [Fact]
    public async Task ExistingAccessAudience_DeniesLockedOutAndUnknownUsers()
    {
        var secret = await EnableAsync(ActivationShareAudience.ExistingAccess);

        Assert.False((await _service.ResolveAsync(secret, Visitor, null)).IsSuccess);

        var locked = UserWithRole(TenantId, SystemRoles.TenantAdmin);
        locked.IsLockedOut = true;
        _users.Setup(x => x.GetByUserIdOrEmailAsync(Visitor)).ReturnsAsync(locked);
        Assert.False((await _service.ResolveAsync(secret, Visitor, null)).IsSuccess);
    }

    [Fact]
    public async Task Admit_AcceptsMatchingActivation()
    {
        var secret = await EnableAsync();
        Assert.True((await _service.AdmitAsync(TenantId, AgentName, ActivationName, secret, Visitor)).IsSuccess);
    }

    [Fact]
    public async Task Admit_ForAnotherActivationOfSameAgent_IsDenied()
    {
        var secret = await EnableAsync();
        var result = await _service.AdmitAsync(TenantId, AgentName, "other-activation", secret, Visitor);
        Assert.Equal(StatusCode.Forbidden, result.StatusCode);
    }

    [Fact]
    public async Task Admit_ForInactiveActivation_IsDenied()
    {
        var secret = await EnableAsync();
        _activation.Active = false;
        var result = await _service.AdmitAsync(TenantId, AgentName, ActivationName, secret, Visitor);
        Assert.Equal(StatusCode.Forbidden, result.StatusCode);
    }

    [Fact]
    public async Task AdmitVisitor_ForInactiveActivation_IsDenied()
    {
        var secret = await EnableAsync();
        Assert.True((await _service.AdmitVisitorAsync(TenantId, secret, Visitor)).IsSuccess);

        _activation.Active = false;

        Assert.Equal(StatusCode.Forbidden, (await _service.AdmitVisitorAsync(TenantId, secret, Visitor)).StatusCode);
    }

    [Fact]
    public async Task Resolve_RejectsOverlongVisitor()
    {
        var secret = await EnableAsync();
        var visitor = new string('a', 400) + "@example.com";
        Assert.False((await _service.ResolveAsync(secret, visitor, TenantId)).IsSuccess);
    }

    [Fact]
    public async Task Get_WhenSecretCannotBeDecrypted_ReturnsViewWithoutSecret()
    {
        await EnableAsync();
        _encryption.Setup(x => x.Decrypt(It.IsAny<string>(), It.IsAny<string>())).Throws(new InvalidOperationException("bad key"));

        var result = await _service.GetAsync(TenantId, ActivationId);

        Assert.True(result.IsSuccess);
        Assert.True(result.Data!.Enabled);
        Assert.Null(result.Data.Secret);
    }

    [Fact]
    public async Task Admit_InAnotherTenant_IsDenied()
    {
        var secret = await EnableAsync();
        Assert.False((await _service.AdmitAsync(OtherTenant, AgentName, ActivationName, secret, Visitor)).IsSuccess);
        Assert.False((await _service.AdmitVisitorAsync(OtherTenant, secret, Visitor)).IsSuccess);
    }

    [Fact]
    public void NormalizeDomains_TrimsLowercasesAndDeduplicates()
    {
        var (domains, error) = ActivationShareService.NormalizeDomains([" @Example.com ", "example.com", "", "corp.example.org"]);

        Assert.Null(error);
        Assert.Equal(["example.com", "corp.example.org"], domains);
    }

    [Fact]
    public void NormalizeDomains_RejectsInvalidAndTooMany()
    {
        Assert.NotNull(ActivationShareService.NormalizeDomains(["not a domain"]).Error);
        Assert.NotNull(ActivationShareService.NormalizeDomains(["localhost"]).Error);
        var many = Enumerable.Range(0, ActivationShareService.MaxDomains + 1).Select(i => $"d{i}.example.com");
        Assert.NotNull(ActivationShareService.NormalizeDomains(many).Error);
    }
}
