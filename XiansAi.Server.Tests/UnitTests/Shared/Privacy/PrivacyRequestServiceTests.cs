using Moq;
using Shared.Configuration;
using Shared.Data.Models;
using Shared.Repositories;
using Shared.Services.Privacy;
using Xunit;

namespace Tests.UnitTests.Shared.Privacy;

public class PrivacyRequestServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);

    private readonly Mock<IUserRepository> _users = new();
    private readonly List<User> _accounts = [];
    private readonly Mock<IPrivacyRequestRepository> _repository = new();
    private readonly List<PrivacyRequest> _stored = [];
    private readonly HmacPseudonymiser _pseudonymiser = new(new PrivacyOptions { PseudonymKey = "key-one-0123456789abcdef0123456789" });
    private readonly PrivacyOptions _options = new() { ErasureDelay = TimeSpan.FromDays(7) };

    public PrivacyRequestServiceTests()
    {
        _users.Setup(u => u.GetByUserIdAsync(It.IsAny<string>()))
            .ReturnsAsync((string id) => _accounts.SingleOrDefault(a => a.UserId == id));
        _users.Setup(u => u.GetAllByUserEmailAsync(It.IsAny<string>()))
            .ReturnsAsync((string email) => _accounts.Where(a => a.Email == email.ToLowerInvariant()).ToList());
        _repository.Setup(r => r.CreateAsync(It.IsAny<PrivacyRequest>()))
            .Callback((PrivacyRequest request) => _stored.Add(request))
            .Returns(Task.CompletedTask);

        _accounts.Add(new User { UserId = "google|9", Email = "alice@example.com", CreatedAt = new DateTime(2021, 1, 1) });
        _accounts.Add(new User { UserId = "auth0|123", Email = "alice@example.com", CreatedAt = new DateTime(2024, 1, 1) });
    }

    private PrivacyRequestService Service(IPrivacyOpenRequestGuard? guard = null)
    {
        var resolver = new PrivacySubjectResolver(
            _users.Object, Mock.Of<ITenantRepository>(), Mock.Of<IConversationRepository>(), Mock.Of<IAppIntegrationRepository>());
        return new PrivacyRequestService(
            _repository.Object,
            new PrivacySubjectHasher(resolver, _pseudonymiser),
            guard ?? new AllowAllOpenRequestGuard(),
            _options,
            new FixedTimeProvider(Now));
    }

    private static PrivacySubjectInput Subject(PrivacySubjectKind kind, string value) => new() { Kind = kind, Value = value };

    private static PrivacyRequester Requester() =>
        new() { UserId = "admin|1", UserHash = "hash-of-admin", ActorType = PrivacyActorType.SysAdmin };

    private static PrivacyScope AllTenants() => new() { AllTenants = true, IncludeAccount = true };

    [Theory]
    [InlineData(PrivacySubjectKind.Email, "alice@example.com")]
    [InlineData(PrivacySubjectKind.Email, " ALICE@example.com ")]
    [InlineData(PrivacySubjectKind.UserId, "google|9")]
    [InlineData(PrivacySubjectKind.UserId, "auth0|123")]
    [InlineData(PrivacySubjectKind.ParticipantId, "alice@example.com")]
    public async Task EveryWayOfNamingThePerson_StoresTheSameSubjectHash(PrivacySubjectKind kind, string value)
    {
        var request = await Service().CreateErasureAsync(Subject(kind, value), Requester(), AllTenants(), CancellationToken.None);

        Assert.Equal(_pseudonymiser.Pseudonymise("google|9"), request.SubjectHash);
        Assert.Equal(_pseudonymiser.Pseudonymise("google|9"), Assert.Single(_stored).SubjectHash);
    }

    [Fact]
    public async Task Erasure_IsStoredPending_AndWaitsTheErasureDelay()
    {
        var request = await Service().CreateErasureAsync(
            Subject(PrivacySubjectKind.Email, " alice@example.com "), Requester(), AllTenants(), CancellationToken.None);

        Assert.Same(request, Assert.Single(_stored));
        Assert.Equal(PrivacyRequestType.Erasure, request.Type);
        Assert.Equal(PrivacyRequestStatus.Pending, request.Status);
        Assert.Equal(Now.UtcDateTime, request.CreatedAt);
        Assert.Equal(Now.UtcDateTime.AddDays(7), request.RunAfter);
        Assert.Equal("alice@example.com", request.Subject.Value);
        Assert.Equal(PrivacyActorType.SysAdmin, request.RequestedBy.ActorType);
        Assert.Equal("hash-of-admin", request.RequestedBy.UserHash);
        Assert.True(request.Scope.AllTenants);
        Assert.True(request.Scope.IncludeAccount);
        Assert.False(string.IsNullOrEmpty(request.Id));
    }

    [Fact]
    public async Task Export_IsBuiltButNotStored_AndRunsAtOnce()
    {
        var request = await Service().NewExportAsync(
            Subject(PrivacySubjectKind.UserId, "google|9"), Requester(), AllTenants(), CancellationToken.None);

        Assert.Empty(_stored);
        Assert.Equal(PrivacyRequestType.Export, request.Type);
        Assert.Equal(Now.UtcDateTime, request.RunAfter);
        Assert.Equal(_pseudonymiser.Pseudonymise("google|9"), request.SubjectHash);
    }

    [Fact]
    public async Task CallerObjects_AreCopied()
    {
        var scope = new PrivacyScope { TenantIds = ["t1"] };
        var request = await Service().CreateErasureAsync(
            Subject(PrivacySubjectKind.UserId, "google|9"), Requester(), scope, CancellationToken.None);

        scope.TenantIds.Add("t2");

        Assert.Equal(["t1"], request.Scope.TenantIds);
    }

    [Fact]
    public async Task BlankSubject_IsRejected()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Service().CreateErasureAsync(
            Subject(PrivacySubjectKind.Email, "  "), Requester(), AllTenants(), CancellationToken.None));
        Assert.Empty(_stored);
    }

    [Fact]
    public async Task Guard_RunsBeforeStoring_AndCanRefuse()
    {
        var guard = new Mock<IPrivacyOpenRequestGuard>();
        guard.Setup(g => g.CheckAsync(It.IsAny<PrivacyRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PrivacyRequestConflictException("existing", PrivacyRequestStatus.Pending));

        var refused = await Assert.ThrowsAsync<PrivacyRequestConflictException>(() => Service(guard.Object).CreateErasureAsync(
            Subject(PrivacySubjectKind.Email, "alice@example.com"), Requester(), AllTenants(), CancellationToken.None));

        Assert.Equal("existing", refused.ExistingRequestId);
        Assert.Empty(_stored);
        guard.Verify(g => g.CheckAsync(
            It.Is<PrivacyRequest>(r => r.SubjectHash == _pseudonymiser.Pseudonymise("google|9")), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Guard_AlsoRunsForExports()
    {
        var guard = new Mock<IPrivacyOpenRequestGuard>();

        await Service(guard.Object).NewExportAsync(
            Subject(PrivacySubjectKind.UserId, "google|9"), Requester(), AllTenants(), CancellationToken.None);

        guard.Verify(g => g.CheckAsync(It.Is<PrivacyRequest>(r => r.Type == PrivacyRequestType.Export), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ListFailed_UsesTheTenantWhenGiven()
    {
        _repository.Setup(r => r.ListByTenantAsync("t1", It.IsAny<IReadOnlyCollection<PrivacyRequestStatus>>(), 20)).ReturnsAsync([]);
        _repository.Setup(r => r.ListAllAsync(It.IsAny<IReadOnlyCollection<PrivacyRequestStatus>>(), 20)).ReturnsAsync([]);

        await Service().ListFailedAsync("t1", 20);
        await Service().ListFailedAsync(null, 20);

        _repository.Verify(r => r.ListByTenantAsync("t1",
            It.Is<IReadOnlyCollection<PrivacyRequestStatus>>(s => s.SequenceEqual(new[] { PrivacyRequestStatus.Failed })), 20), Times.Once);
        _repository.Verify(r => r.ListAllAsync(
            It.Is<IReadOnlyCollection<PrivacyRequestStatus>>(s => s.SequenceEqual(new[] { PrivacyRequestStatus.Failed })), 20), Times.Once);
    }
}

/// <summary>A clock that stands still, for tests.</summary>
internal sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
{
    private DateTimeOffset _now = now;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now = _now.Add(by);
}
