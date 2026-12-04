using Moq;
using Shared.Configuration;
using Shared.Data.Models;
using Shared.Repositories;
using Shared.Services.Privacy;
using Xunit;

namespace Tests.UnitTests.Shared.Privacy;

public class PrivacySubjectHasherTests
{
    private readonly Mock<IUserRepository> _users = new();
    private readonly List<User> _accounts = [];
    private readonly HmacPseudonymiser _pseudonymiser = new(new PrivacyOptions { PseudonymKey = "key-one-0123456789abcdef0123456789" });

    public PrivacySubjectHasherTests()
    {
        _users.Setup(u => u.GetByUserIdAsync(It.IsAny<string>()))
            .ReturnsAsync((string id) => _accounts.SingleOrDefault(a => a.UserId == id));
        _users.Setup(u => u.GetAllByUserEmailAsync(It.IsAny<string>()))
            .ReturnsAsync((string email) => _accounts.Where(a => a.Email == email.ToLowerInvariant()).ToList());

        _accounts.Add(new User { UserId = "google|9", Email = "alice@example.com", CreatedAt = new DateTime(2021, 1, 1) });
        _accounts.Add(new User { UserId = "auth0|123", Email = "alice@example.com", CreatedAt = new DateTime(2024, 1, 1) });
    }

    private Task<string> HashAsync(PrivacySubjectKind kind, string value)
    {
        var resolver = new PrivacySubjectResolver(
            _users.Object, Mock.Of<ITenantRepository>(), Mock.Of<IConversationRepository>(), Mock.Of<IAppIntegrationRepository>());

        return new PrivacySubjectHasher(resolver, _pseudonymiser)
            .HashAsync(new PrivacySubjectInput { Kind = kind, Value = value }, CancellationToken.None);
    }

    [Theory]
    [InlineData(PrivacySubjectKind.Email, "alice@example.com")]
    [InlineData(PrivacySubjectKind.Email, " ALICE@example.com")]
    [InlineData(PrivacySubjectKind.UserId, "google|9")]
    [InlineData(PrivacySubjectKind.UserId, "auth0|123")]
    [InlineData(PrivacySubjectKind.ParticipantId, "alice@example.com")]
    public async Task EveryWayOfNamingThePerson_GivesTheSameHash(PrivacySubjectKind kind, string value)
    {
        Assert.Equal(_pseudonymiser.Pseudonymise("google|9"), await HashAsync(kind, value));
    }

    [Fact]
    public async Task AnotherPerson_GetsAnotherHash()
    {
        Assert.NotEqual(
            await HashAsync(PrivacySubjectKind.Email, "alice@example.com"),
            await HashAsync(PrivacySubjectKind.Email, "bob@example.com"));
    }
}
