using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using Shared.Configuration;
using Shared.Data;
using Shared.Data.Models;
using Shared.Repositories;
using Shared.Services.Privacy;
using Tests.TestUtils;
using Xunit;

namespace Tests.UnitTests.Shared.Privacy;

/// <summary>
/// Runs the worker against MongoDB with a fake erasure processor, so claiming, retries and leases are real.
/// </summary>
public class PrivacyRequestWorkerTests : IClassFixture<MongoDbFixture>
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);

    private readonly MongoDbFixture _fixture;
    private readonly IMongoCollection<PrivacyRequest> _collection;
    private readonly FixedTimeProvider _clock = new(Now);
    private readonly PrivacyOptions _options = new()
    {
        Enabled = true,
        MaxAttempts = 3,
        BatchSize = 5,
        LeaseDuration = TimeSpan.FromMinutes(30),
        RetryBaseDelay = TimeSpan.FromMinutes(1),
        RetryMaxDelay = TimeSpan.FromMinutes(10)
    };

    public PrivacyRequestWorkerTests(MongoDbFixture fixture)
    {
        _fixture = fixture;
        fixture.Database.DropCollection("privacy_requests");
        _collection = fixture.Database.GetCollection<PrivacyRequest>("privacy_requests");
    }

    private PrivacyRequestRepository Repository()
    {
        var databaseService = new Mock<IDatabaseService>();
        databaseService.Setup(x => x.GetDatabaseAsync()).ReturnsAsync(_fixture.Database);
        return new PrivacyRequestRepository(databaseService.Object, NullLogger<PrivacyRequestRepository>.Instance);
    }

    private PrivacyRequestWorker Worker(Func<PrivacyRequest, IPrivacyRequestRepository, Task<PrivacyErasureOutcome>> process, double jitter = 1.0)
    {
        var services = new ServiceCollection()
            .AddScoped<IPrivacyRequestRepository>(_ => Repository())
            .AddScoped<IPrivacyErasureProcessor>(provider =>
                new FakeProcessor(provider.GetRequiredService<IPrivacyRequestRepository>(), process))
            .BuildServiceProvider();

        return new PrivacyRequestWorker(
            _options, services.GetRequiredService<IServiceScopeFactory>(), _clock, NullLogger<PrivacyRequestWorker>.Instance, () => jitter);
    }

    // A processor that finishes the request the way the real one does.
    private Task<PrivacyErasureOutcome> Complete(PrivacyRequest request, IPrivacyRequestRepository repository) =>
        repository.CompleteAsync(request.Id, request.LeaseId!, _clock.GetUtcNow().UtcDateTime)
            .ContinueWith(done => done.Result ? PrivacyErasureOutcome.Completed : PrivacyErasureOutcome.LeaseLost);

    private static Task<PrivacyErasureOutcome> Incomplete(PrivacyRequest request, IPrivacyRequestRepository repository) =>
        Task.FromResult(new PrivacyErasureOutcome(PrivacyErasureOutcomeKind.Incomplete, "System.TimeoutException"));

    private async Task<PrivacyRequest> InsertDueAsync(int attempts = 0, PrivacyRequestStatus status = PrivacyRequestStatus.Pending,
        DateTime? leaseExpiresAt = null)
    {
        var request = new PrivacyRequest
        {
            Id = ObjectId.GenerateNewId().ToString(),
            Type = PrivacyRequestType.Erasure,
            Status = status,
            Subject = new PrivacySubjectInput { Kind = PrivacySubjectKind.UserId, Value = "alice" },
            Scope = new PrivacyScope { AllTenants = true, IncludeAccount = true },
            RequestedBy = new PrivacyRequester { UserId = "sys", UserHash = "hash-of-sys", ActorType = PrivacyActorType.SysAdmin },
            SubjectHash = "hash-of-alice",
            CreatedAt = Now.UtcDateTime.AddDays(-8),
            RunAfter = Now.UtcDateTime.AddDays(-1),
            Attempts = attempts,
            LeaseId = leaseExpiresAt == null ? null : "crashed-worker",
            LeaseExpiresAt = leaseExpiresAt
        };
        await _collection.InsertOneAsync(request);
        return request;
    }

    private async Task<PrivacyRequest> StoredAsync(string id) => await _collection.Find(r => r.Id == id).FirstAsync();

    [Fact]
    public async Task ADueErasure_IsClaimedAndProcessed()
    {
        var request = await InsertDueAsync();

        var tick = await Worker(Complete).ProcessDueAsync(CancellationToken.None);

        Assert.Equal(1, tick.Claimed);
        Assert.Equal(1, tick.Completed);
        Assert.Equal(PrivacyRequestStatus.Completed, (await StoredAsync(request.Id)).Status);
    }

    [Fact]
    public async Task NotYetDue_IsLeftAlone()
    {
        var request = await InsertDueAsync();
        await _collection.UpdateOneAsync(r => r.Id == request.Id,
            Builders<PrivacyRequest>.Update.Set(r => r.RunAfter, Now.UtcDateTime.AddDays(1)));

        var tick = await Worker(Complete).ProcessDueAsync(CancellationToken.None);

        Assert.Equal(0, tick.Claimed);
        Assert.Equal(PrivacyRequestStatus.Pending, (await StoredAsync(request.Id)).Status);
    }

    [Fact]
    public async Task AnIncompleteAttempt_IsRetriedWithBackoff_ThenFailedAfterTheLastAttempt()
    {
        var request = await InsertDueAsync();
        var worker = Worker(Incomplete);

        var first = await worker.ProcessDueAsync(CancellationToken.None);

        Assert.Equal(1, first.Retried);
        var afterFirst = await StoredAsync(request.Id);
        Assert.Equal(PrivacyRequestStatus.Running, afterFirst.Status);
        Assert.Null(afterFirst.LeaseId); // the worker no longer holds it
        Assert.Equal(Now.UtcDateTime.AddMinutes(1), afterFirst.NextAttemptAt);
        Assert.Equal("System.TimeoutException", afterFirst.LastError);

        // Not due again until the backoff has passed.
        Assert.Equal(0, (await worker.ProcessDueAsync(CancellationToken.None)).Claimed);

        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, (await worker.ProcessDueAsync(CancellationToken.None)).Retried);
        Assert.Equal(Now.UtcDateTime.AddMinutes(1 + 2), (await StoredAsync(request.Id)).NextAttemptAt); // doubled

        _clock.Advance(TimeSpan.FromMinutes(2));
        var last = await worker.ProcessDueAsync(CancellationToken.None);

        Assert.Equal(1, last.Failed);
        var failed = await StoredAsync(request.Id);
        Assert.Equal(PrivacyRequestStatus.Failed, failed.Status);
        Assert.Equal(3, failed.Attempts);
        Assert.NotNull(failed.FailedAt);
    }

    [Fact]
    public async Task ARejectedRequest_FailsAtOnce()
    {
        var request = await InsertDueAsync();

        var tick = await Worker((_, _) => Task.FromResult(
            new PrivacyErasureOutcome(PrivacyErasureOutcomeKind.Rejected, "A shared participant ID."))).ProcessDueAsync(CancellationToken.None);

        Assert.Equal(1, tick.Failed);
        var stored = await StoredAsync(request.Id);
        Assert.Equal(PrivacyRequestStatus.Failed, stored.Status);
        Assert.Equal("A shared participant ID.", stored.LastError);
    }

    [Fact]
    public async Task AnException_CountsAsAnIncompleteAttempt_WithoutItsMessage()
    {
        var request = await InsertDueAsync();

        var tick = await Worker((_, _) => throw new InvalidOperationException("mentions alice@example.com"))
            .ProcessDueAsync(CancellationToken.None);

        Assert.Equal(1, tick.Retried);
        Assert.Equal(typeof(InvalidOperationException).FullName, (await StoredAsync(request.Id)).LastError);
    }

    [Fact]
    public async Task ALostLease_IsNotOverwritten()
    {
        var request = await InsertDueAsync();

        var tick = await Worker(async (claimed, _) =>
        {
            // Another worker took the request over meanwhile.
            await _collection.UpdateOneAsync(r => r.Id == claimed.Id, Builders<PrivacyRequest>.Update.Set(r => r.LeaseId, "other-worker"));
            return new PrivacyErasureOutcome(PrivacyErasureOutcomeKind.Incomplete, "System.TimeoutException");
        }).ProcessDueAsync(CancellationToken.None);

        Assert.Equal(1, tick.LeaseLost);
        var stored = await StoredAsync(request.Id);
        Assert.Equal("other-worker", stored.LeaseId);
        Assert.Null(stored.NextAttemptAt);
    }

    [Fact]
    public async Task ARequestOverTheAttemptLimit_IsFailedWithoutProcessing()
    {
        var request = await InsertDueAsync(attempts: 3); // the claim makes it the 4th attempt
        var processed = false;

        var tick = await Worker((r, repo) => { processed = true; return Complete(r, repo); }).ProcessDueAsync(CancellationToken.None);

        Assert.False(processed);
        Assert.Equal(1, tick.Failed);
        Assert.Equal(PrivacyRequestStatus.Failed, (await StoredAsync(request.Id)).Status);
    }

    [Fact]
    public async Task ARequestLeftRunningByACrashedWorker_IsResumedOnceItsLeaseRunsOut()
    {
        var request = await InsertDueAsync(attempts: 1, status: PrivacyRequestStatus.Running, leaseExpiresAt: Now.UtcDateTime.AddMinutes(-1));

        var tick = await Worker(Complete).ProcessDueAsync(CancellationToken.None);

        Assert.Equal(1, tick.Completed);
        Assert.Equal(PrivacyRequestStatus.Completed, (await StoredAsync(request.Id)).Status);
    }

    [Fact]
    public async Task TwoWorkers_NeverProcessTheSameRequest()
    {
        for (var i = 0; i < 20; i++)
        {
            await InsertDueAsync();
        }

        var processed = new ConcurrentBag<string>();
        Func<PrivacyRequest, IPrivacyRequestRepository, Task<PrivacyErasureOutcome>> process = async (request, repository) =>
        {
            processed.Add(request.Id);
            await Task.Yield();
            return await Complete(request, repository);
        };
        var a = Worker(process);
        var b = Worker(process);

        for (var round = 0; round < 4; round++)
        {
            await Task.WhenAll(a.ProcessDueAsync(CancellationToken.None), b.ProcessDueAsync(CancellationToken.None));
        }

        Assert.Equal(20, processed.Count);
        Assert.Equal(20, processed.Distinct().Count());
        Assert.Equal(20, await _collection.CountDocumentsAsync(r => r.Status == PrivacyRequestStatus.Completed));
    }

    [Theory]
    [InlineData(1, 1.0, 60)]     // base delay
    [InlineData(2, 1.0, 120)]    // doubled
    [InlineData(5, 1.0, 600)]    // capped at the maximum
    [InlineData(2, 0.0, 60)]     // jitter spreads it down to half
    public void RetryDelay_DoublesPerAttempt_UpToTheMaximum(int attempt, double jitter, int expectedSeconds)
    {
        var worker = Worker(Complete, jitter);

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), worker.RetryDelay(attempt));
    }

    private sealed class FakeProcessor(
        IPrivacyRequestRepository repository,
        Func<PrivacyRequest, IPrivacyRequestRepository, Task<PrivacyErasureOutcome>> process) : IPrivacyErasureProcessor
    {
        public Task<PrivacyErasureOutcome> ProcessAsync(PrivacyRequest request, CancellationToken cancellationToken) =>
            process(request, repository);
    }
}
