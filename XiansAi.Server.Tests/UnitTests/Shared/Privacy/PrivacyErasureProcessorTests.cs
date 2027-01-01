using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using Shared.Data;
using Shared.Data.Models;
using Shared.Repositories;
using Shared.Services.Privacy;
using Tests.TestUtils;
using Xunit;

namespace Tests.UnitTests.Shared.Privacy;

/// <summary>
/// Runs against MongoDB, so the lease-checked writes are real. Contributors and discovery are fakes that record calls.
/// </summary>
public class PrivacyErasureProcessorTests : IClassFixture<MongoDbFixture>
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);

    private readonly PrivacyRequestRepository _repository;
    private readonly IMongoCollection<PrivacyRequest> _collection;
    private readonly FixedTimeProvider _clock = new(Now);
    private readonly Mock<IPrivacySubjectResolver> _resolver = new();
    private readonly FakeDiscovery _discovery = new();
    private readonly List<string> _calls = [];
    private readonly PrivacySubject _subject = new() { UserIds = ["alice"], TenantIds = ["t1"] };

    public PrivacyErasureProcessorTests(MongoDbFixture fixture)
    {
        fixture.Database.DropCollection("privacy_requests");
        _collection = fixture.Database.GetCollection<PrivacyRequest>("privacy_requests");
        var databaseService = new Mock<IDatabaseService>();
        databaseService.Setup(x => x.GetDatabaseAsync()).ReturnsAsync(fixture.Database);
        _repository = new PrivacyRequestRepository(databaseService.Object, NullLogger<PrivacyRequestRepository>.Instance);

        _resolver.Setup(r => r.ResolveAsync(It.IsAny<PrivacySubjectInput>(), It.IsAny<PrivacyScope>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_subject);
    }

    private PrivacyErasureProcessor Processor(params IPersonalDataContributor[] contributors) => new(
        _repository, _resolver.Object, contributors, _discovery, _clock, NullLogger<PrivacyErasureProcessor>.Instance);

    private FakeContributor Contributor(string name, int order, Func<int, Exception?>? failOnCall = null) =>
        new(name, order, _calls, failOnCall);

    private async Task<PrivacyRequest> ClaimNewAsync(bool includeAccount = true)
    {
        await _repository.CreateAsync(new PrivacyRequest
        {
            Id = ObjectId.GenerateNewId().ToString(),
            Type = PrivacyRequestType.Erasure,
            Subject = new PrivacySubjectInput { Kind = PrivacySubjectKind.UserId, Value = "alice" },
            Scope = new PrivacyScope { TenantIds = ["t1"], AllTenants = includeAccount, IncludeAccount = includeAccount },
            RequestedBy = new PrivacyRequester { UserId = "sys", UserHash = "hash-of-sys", ActorType = PrivacyActorType.SysAdmin },
            SubjectHash = "hash-of-alice",
            CreatedAt = Now.UtcDateTime.AddDays(-8),
            RunAfter = Now.UtcDateTime.AddDays(-1)
        });
        return await ClaimAsync();
    }

    private async Task<PrivacyRequest> ClaimAsync() =>
        Assert.Single(await _repository.ClaimDueBatchAsync("worker", _clock.GetUtcNow().UtcDateTime, TimeSpan.FromMinutes(30), 10));

    private async Task<PrivacyRequest> StoredAsync(string id) => (await _repository.GetByIdAsync(id))!;

    [Fact]
    public async Task RunsEveryContributorInOrder_TheAccountLast_ThenCompletes()
    {
        var request = await ClaimNewAsync();
        var processor = Processor(Contributor("account", 1000), Contributor("contacts", 20), Contributor("conversations", 10));

        var outcome = await processor.ProcessAsync(request, CancellationToken.None);

        Assert.Equal(PrivacyErasureOutcomeKind.Completed, outcome.Kind);
        Assert.Equal(["conversations", "contacts", "account"], _calls);
        var stored = await StoredAsync(request.Id);
        Assert.Equal(PrivacyRequestStatus.Completed, stored.Status);
        Assert.All(stored.Results, result => Assert.Equal(PrivacyContributorStatus.Succeeded, result.Status));
        Assert.Equal(3, stored.Results.Count);
        Assert.Null(stored.ResolvedSubject); // scrubbed on completion
    }

    [Fact]
    public async Task ResultsCarryTheContributorsCountsAndNotes()
    {
        var request = await ClaimNewAsync();

        await Processor(Contributor("contacts", 20)).ProcessAsync(request, CancellationToken.None);

        var result = Assert.Single((await StoredAsync(request.Id)).Results);
        Assert.Equal(7, result.ItemsAffected);
        Assert.Equal(["note from contacts"], result.Notes);
        Assert.Equal(Now.UtcDateTime, result.CompletedAt);
    }

    [Fact]
    public async Task AFailure_StopsTheRun_AndARetryResumesWhereItStopped()
    {
        var contacts = Contributor("contacts", 20, call => call == 1 ? new InvalidOperationException("broken: alice@example.com") : null);
        var processor = Processor(Contributor("conversations", 10), contacts, Contributor("account", 1000));

        var first = await processor.ProcessAsync(await ClaimNewAsync(), CancellationToken.None);

        Assert.Equal(PrivacyErasureOutcomeKind.Incomplete, first.Kind);
        Assert.Equal(typeof(InvalidOperationException).FullName, first.Error); // no identifiers in the stored error
        Assert.Equal(["conversations", "contacts"], _calls); // the account is not erased after a failure
        var request = (await _collection.Find(_ => true).FirstAsync());
        Assert.Equal(PrivacyContributorStatus.Succeeded, request.Results.Single(r => r.Name == "conversations").Status);
        Assert.Equal(PrivacyContributorStatus.Failed, request.Results.Single(r => r.Name == "contacts").Status);
        Assert.NotNull(request.ResolvedSubject);

        // The worker would schedule a retry; release the lease and claim again.
        await _repository.MarkRetryAsync(request.Id, request.LeaseId!, Now.UtcDateTime, first.Error);
        _calls.Clear();
        var second = await processor.ProcessAsync(await ClaimAsync(), CancellationToken.None);

        Assert.Equal(PrivacyErasureOutcomeKind.Completed, second.Kind);
        Assert.Equal(["contacts", "account"], _calls);
        _resolver.Verify(r => r.ResolveAsync(It.IsAny<PrivacySubjectInput>(), It.IsAny<PrivacyScope>(), It.IsAny<CancellationToken>()),
            Times.Once); // the saved identifiers are reused
    }

    [Fact]
    public async Task TenantOnlyErasure_KeepsTheAccount_AndCompletes()
    {
        var request = await ClaimNewAsync(includeAccount: false);
        _discovery.Remaining["account"] = 1;

        var outcome = await Processor(Contributor("conversations", 10), Contributor("account", 1000)).ProcessAsync(request, CancellationToken.None);

        Assert.Equal(PrivacyErasureOutcomeKind.Completed, outcome.Kind);
        Assert.Equal(PrivacyRequestStatus.Completed, (await StoredAsync(request.Id)).Status);
    }

    [Fact]
    public async Task AllTenantErasure_WithTheAccountStillFound_IsIncomplete_AndErasesItAgainNextTime()
    {
        var request = await ClaimNewAsync(includeAccount: true);
        _discovery.Remaining["account"] = 1;
        var processor = Processor(Contributor("conversations", 10), Contributor("account", 1000));

        var outcome = await processor.ProcessAsync(request, CancellationToken.None);

        Assert.Equal(PrivacyErasureOutcomeKind.Incomplete, outcome.Kind);
        Assert.Contains("account", outcome.Error);
        var stored = await StoredAsync(request.Id);
        Assert.Equal(PrivacyRequestStatus.Running, stored.Status);
        Assert.Equal(PrivacyContributorStatus.Failed, stored.Results.Single(r => r.Name == "account").Status);

        await _repository.MarkRetryAsync(stored.Id, stored.LeaseId!, Now.UtcDateTime, outcome.Error);
        _discovery.Remaining.Clear();
        _calls.Clear();
        var retry = await processor.ProcessAsync(await ClaimAsync(), CancellationToken.None);

        Assert.Equal(PrivacyErasureOutcomeKind.Completed, retry.Kind);
        Assert.Equal(["account"], _calls); // only the area that still had records
    }

    [Fact]
    public async Task ADeletedAreaWithRecordsLeft_IsIncomplete()
    {
        var request = await ClaimNewAsync(includeAccount: false);
        _discovery.Remaining["conversations"] = 2;

        var outcome = await Processor(Contributor("conversations", 10)).ProcessAsync(request, CancellationToken.None);

        Assert.Equal(PrivacyErasureOutcomeKind.Incomplete, outcome.Kind);
        Assert.Contains("conversations", outcome.Error);
    }

    [Fact]
    public async Task LostLease_StopsWithoutWritingAgain()
    {
        var request = await ClaimNewAsync();
        // Another worker took the request over after this one's lease ran out.
        await _collection.UpdateOneAsync(r => r.Id == request.Id, Builders<PrivacyRequest>.Update.Set(r => r.LeaseId, "other-worker"));

        var outcome = await Processor(Contributor("conversations", 10), Contributor("account", 1000)).ProcessAsync(request, CancellationToken.None);

        Assert.Equal(PrivacyErasureOutcomeKind.LeaseLost, outcome.Kind);
        var stored = await StoredAsync(request.Id);
        Assert.Empty(stored.Results);
        Assert.Null(stored.ResolvedSubject);
        Assert.Empty(_calls); // stopped as soon as the resolved subject could not be saved
    }

    [Fact]
    public async Task ASharedParticipantId_IsRejected()
    {
        _resolver.Setup(r => r.ResolveAsync(It.IsAny<PrivacySubjectInput>(), It.IsAny<PrivacyScope>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PrivacyRequestException("The subject's identifiers include a shared participant ID."));

        var outcome = await Processor(Contributor("conversations", 10)).ProcessAsync(await ClaimNewAsync(), CancellationToken.None);

        Assert.Equal(PrivacyErasureOutcomeKind.Rejected, outcome.Kind);
        Assert.Equal("The subject's identifiers include a shared participant ID.", outcome.Error);
        Assert.Empty(_calls);
    }

    private sealed class FakeContributor(string name, int order, List<string> calls, Func<int, Exception?>? failOnCall)
        : IPersonalDataContributor
    {
        private int _count;

        public string Name { get; } = name;

        public int Order { get; } = order;

        public Task ExportAsync(PrivacySubject subject, PrivacyScope scope, IExportWriter writer, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<ContributorErasureResult> EraseAsync(PrivacySubject subject, PrivacyScope scope, CancellationToken cancellationToken)
        {
            calls.Add(Name);
            var failure = failOnCall?.Invoke(++_count);
            return failure != null
                ? Task.FromException<ContributorErasureResult>(failure)
                : Task.FromResult(new ContributorErasureResult(7, [$"note from {Name}"]));
        }
    }

    private sealed class FakeDiscovery : IPersonalDataDiscovery
    {
        public Dictionary<string, long> Remaining { get; } = [];

        public Task<IReadOnlyList<DiscoveredPersonalData>> DiscoverAsync(
            PrivacySubject subject, PrivacyScope scope, CancellationToken cancellationToken)
        {
            IReadOnlyList<DiscoveredPersonalData> rows = Remaining
                .Select(pair => new DiscoveredPersonalData(pair.Key, $"{pair.Key}_collection", pair.Value))
                .ToList();
            return Task.FromResult(rows);
        }
    }
}
