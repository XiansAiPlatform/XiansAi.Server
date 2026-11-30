using Features.AdminApi.Auth;
using Features.AdminApi.Endpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shared.Auth;
using Shared.Data.Models;
using Shared.Repositories;
using Shared.Services;
using Shared.Utils.Services;

namespace Tests.UnitTests.Features.AdminApi.Auth;

/// <summary>
/// The two #179 filters. <see cref="ShareVisitorDenyFilter"/> only ever denies, and only for clients
/// that opt in. <see cref="ShareSecretAdmissionFilter"/> only acts on requests that carry a share
/// secret, and a denial never reaches the handler.
/// </summary>
public class ShareFiltersTests
{
    private const string TenantId = "tenant-a";
    private const string Visitor = "visitor@example.com";
    private const string Secret = "share-secret";

    private readonly Mock<IUserRepository> _users = new();
    private readonly Mock<IActivationShareService> _shares = new();
    private readonly Mock<IMessageFileStorage> _files = new();

    private static ITenantContext Caller(string? onBehalfOf, UserType type = UserType.UserApiKey)
    {
        var context = new Mock<ITenantContext>();
        context.SetupGet(x => x.UserType).Returns(type);
        context.SetupGet(x => x.OnBehalfOf).Returns(onBehalfOf);
        context.SetupGet(x => x.TenantId).Returns(TenantId);
        return context.Object;
    }

    private HttpContext Http(
        ITenantContext caller,
        IDictionary<string, string>? headers = null,
        string? query = null,
        string? fileId = null,
        string endpoint = "SendMessageForAdminApi")
    {
        var services = new ServiceCollection();
        services.AddSingleton(caller);
        services.AddSingleton(_users.Object);
        services.AddSingleton(_shares.Object);
        services.AddSingleton(_files.Object);
        services.AddLogging();

        var http = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        http.Request.RouteValues["tenantId"] = TenantId;
        if (fileId != null) http.Request.RouteValues["fileId"] = fileId;
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            http.Request.Headers[name] = value;
        }
        if (query != null) http.Request.QueryString = new QueryString(query);
        http.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(new EndpointNameMetadata(endpoint)), endpoint));
        return http;
    }

    private static async Task<(object? Result, bool ReachedHandler)> InvokeAsync(
        IEndpointFilter filter, HttpContext http, params object[] arguments)
    {
        var reached = false;
        var result = await filter.InvokeAsync(
            new DefaultEndpointFilterInvocationContext(http, arguments),
            _ =>
            {
                reached = true;
                return ValueTask.FromResult<object?>(Results.Ok());
            });
        return (result, reached);
    }

    private static void AssertForbidden(object? result) =>
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);

    private static readonly Dictionary<string, string> OptIn = new() { [ShareVisitorDenyFilter.HeaderName] = "true" };

    private static User Member(string tenant, bool approved = true) => new()
    {
        UserId = "user-1",
        Email = Visitor,
        TenantRoles = [new TenantRole { Tenant = tenant, Roles = [SystemRoles.TenantUser], IsApproved = approved }]
    };

    // ----- ShareVisitorDenyFilter -----

    [Fact]
    public async Task DenyFilter_WithoutOptIn_LeavesExistingClientsUnchanged()
    {
        var (_, reached) = await InvokeAsync(new ShareVisitorDenyFilter(), Http(Caller("any-label-not-a-user")));

        Assert.True(reached);
        _users.Verify(x => x.GetByUserIdOrEmailAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task DenyFilter_OptedIn_AllowsApprovedMember()
    {
        _users.Setup(x => x.GetByUserIdOrEmailAsync(Visitor)).ReturnsAsync(Member(TenantId));
        var (_, reached) = await InvokeAsync(new ShareVisitorDenyFilter(), Http(Caller(Visitor), OptIn));
        Assert.True(reached);
    }

    [Fact]
    public async Task DenyFilter_OptedIn_AllowsSysAdmin()
    {
        _users.Setup(x => x.GetByUserIdOrEmailAsync(Visitor)).ReturnsAsync(new User { UserId = "u", Email = Visitor, IsSysAdmin = true });
        var (_, reached) = await InvokeAsync(new ShareVisitorDenyFilter(), Http(Caller(Visitor), OptIn));
        Assert.True(reached);
    }

    [Fact]
    public async Task DenyFilter_OptedIn_DeniesShareOnlyVisitor()
    {
        _users.Setup(x => x.GetByUserIdOrEmailAsync(Visitor)).ReturnsAsync(new User { UserId = "u", Email = Visitor });
        var (result, reached) = await InvokeAsync(new ShareVisitorDenyFilter(), Http(Caller(Visitor), OptIn));
        Assert.False(reached);
        AssertForbidden(result);
    }

    [Theory]
    [InlineData("other-tenant", true)]
    [InlineData(TenantId, false)]
    public async Task DenyFilter_OptedIn_DeniesRoleElsewhereOrUnapproved(string tenant, bool approved)
    {
        _users.Setup(x => x.GetByUserIdOrEmailAsync(Visitor)).ReturnsAsync(Member(tenant, approved));
        var (result, reached) = await InvokeAsync(new ShareVisitorDenyFilter(), Http(Caller(Visitor), OptIn));
        Assert.False(reached);
        AssertForbidden(result);
    }

    [Fact]
    public async Task DenyFilter_OptedIn_DeniesMissingOrInvalidIdentity()
    {
        var (result, reached) = await InvokeAsync(new ShareVisitorDenyFilter(), Http(Caller(null), OptIn));
        Assert.False(reached);
        AssertForbidden(result);
    }

    [Fact]
    public async Task DenyFilter_OptedIn_DeniesLockedOutMember()
    {
        var user = Member(TenantId);
        user.IsLockedOut = true;
        _users.Setup(x => x.GetByUserIdOrEmailAsync(Visitor)).ReturnsAsync(user);
        var (_, reached) = await InvokeAsync(new ShareVisitorDenyFilter(), Http(Caller(Visitor), OptIn));
        Assert.False(reached);
    }

    // ----- ShareSecretAdmissionFilter -----

    private static readonly Dictionary<string, string> WithSecret = new() { [ShareSecretAdmissionFilter.HeaderName] = Secret };

    private static AdminSendMessageRequest Send(string participantId) => new()
    {
        AgentName = "Helper",
        ActivationName = "support",
        ParticipantId = participantId,
        Text = "hi"
    };

    private void Admits(bool admitted) =>
        _shares.Setup(x => x.AdmitAsync(TenantId, "Helper", "support", Secret, Visitor))
            .ReturnsAsync(admitted ? ServiceResult.Success() : ServiceResult.Failure("denied", StatusCode.Forbidden));

    [Fact]
    public async Task Admission_WithoutSecret_LeavesRequestUnchanged()
    {
        var (_, reached) = await InvokeAsync(new ShareSecretAdmissionFilter(), Http(Caller(null)), Send("someone"));

        Assert.True(reached);
        _shares.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Admission_AdmitsMatchingSendBody()
    {
        Admits(true);
        var (_, reached) = await InvokeAsync(new ShareSecretAdmissionFilter(), Http(Caller(Visitor), WithSecret), Send(Visitor));
        Assert.True(reached);
    }

    [Fact]
    public async Task Admission_ReadsTargetFromQuery()
    {
        Admits(true);
        var http = Http(Caller(Visitor), WithSecret, $"?agentName=Helper&activationName=support&participantId={Uri.EscapeDataString(Visitor)}");
        var (_, reached) = await InvokeAsync(new ShareSecretAdmissionFilter(), http);
        Assert.True(reached);
    }

    [Fact]
    public async Task Admission_DeniedShare_NeverReachesHandler()
    {
        Admits(false);
        var (result, reached) = await InvokeAsync(new ShareSecretAdmissionFilter(), Http(Caller(Visitor), WithSecret), Send(Visitor));
        Assert.False(reached);
        AssertForbidden(result);
    }

    [Fact]
    public async Task Admission_ParticipantOtherThanVisitor_IsDenied()
    {
        Admits(true);
        var (result, reached) = await InvokeAsync(new ShareSecretAdmissionFilter(), Http(Caller(Visitor), WithSecret), Send("someone-else@example.com"));
        Assert.False(reached);
        AssertForbidden(result);
    }

    [Fact]
    public async Task Admission_WithoutOnBehalfOf_IsDenied()
    {
        var (_, reached) = await InvokeAsync(new ShareSecretAdmissionFilter(), Http(Caller(null), WithSecret), Send(Visitor));
        Assert.False(reached);
    }

    [Fact]
    public async Task Admission_RouteWithoutTarget_IsDenied()
    {
        var (_, reached) = await InvokeAsync(new ShareSecretAdmissionFilter(), Http(Caller(Visitor), WithSecret));
        Assert.False(reached);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Admission_FileDownload_RequiresVisitorsOwnFile(bool owned, bool expected)
    {
        _shares.Setup(x => x.AdmitVisitorAsync(TenantId, Secret, Visitor)).ReturnsAsync(ServiceResult.Success());
        _files.Setup(x => x.ResolveReferenceAsync(TenantId, Visitor, "file-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(owned ? new StoredFileRef { FileId = "file-1", FileName = "a.txt", ContentType = "text/plain" } : null);

        var (_, reached) = await InvokeAsync(
            new ShareSecretAdmissionFilter(),
            Http(Caller(Visitor), WithSecret, fileId: "file-1", endpoint: ShareSecretAdmissionFilter.FileDownloadEndpoint));

        Assert.Equal(expected, reached);
    }

    [Fact]
    public async Task Admission_FileDownload_DeniedShare_SkipsOwnershipLookup()
    {
        _shares.Setup(x => x.AdmitVisitorAsync(TenantId, Secret, Visitor))
            .ReturnsAsync(ServiceResult.Failure("denied", StatusCode.Forbidden));

        var (result, reached) = await InvokeAsync(
            new ShareSecretAdmissionFilter(),
            Http(Caller(Visitor), WithSecret, fileId: "file-1", endpoint: ShareSecretAdmissionFilter.FileDownloadEndpoint));

        Assert.False(reached);
        AssertForbidden(result);
        _files.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Admission_RouteWithoutEndpointName_IsDenied()
    {
        Admits(true);
        var http = Http(Caller(Visitor), WithSecret, $"?agentName=Helper&activationName=support&participantId={Uri.EscapeDataString(Visitor)}");
        http.SetEndpoint(new Endpoint(null, EndpointMetadataCollection.Empty, "unnamed"));

        var (result, reached) = await InvokeAsync(new ShareSecretAdmissionFilter(), http);

        Assert.False(reached);
        AssertForbidden(result);
    }

    [Theory]
    [InlineData("MarkThreadReadForAdminApi")]
    [InlineData("DeleteMessagesByActivationForAdminApi")]
    [InlineData("GetUnreadCountsForAdminApi")]
    public async Task Admission_RouteOutsideShareVisit_IsDeniedEvenWithMatchingQuery(string endpoint)
    {
        Admits(true);
        var http = Http(
            Caller(Visitor),
            WithSecret,
            $"?agentName=Helper&activationName=support&participantId={Uri.EscapeDataString(Visitor)}",
            endpoint: endpoint);

        var (result, reached) = await InvokeAsync(new ShareSecretAdmissionFilter(), http);

        Assert.False(reached);
        AssertForbidden(result);
        _shares.VerifyNoOtherCalls();
    }
}
