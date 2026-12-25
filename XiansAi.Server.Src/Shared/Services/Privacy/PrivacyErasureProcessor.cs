using Shared.Data.Models;
using Shared.Repositories;

namespace Shared.Services.Privacy;

/// <summary>Runs one erasure that <see cref="PrivacyRequestWorker"/> claimed.</summary>
public interface IPrivacyErasureProcessor
{
    /// <summary>
    /// Erases the person's data for a claimed request. Every write carries the claim's lease ID, and processing stops
    /// as soon as one is refused, because another worker now holds the request.
    /// </summary>
    Task<PrivacyErasureOutcome> ProcessAsync(PrivacyRequest request, CancellationToken cancellationToken);
}

public enum PrivacyErasureOutcomeKind
{
    /// <summary>Every area was erased and the request is completed.</summary>
    Completed,

    /// <summary>Some areas are not erased yet. The worker retries the request, or fails it after the last attempt.</summary>
    Incomplete,

    /// <summary>The request can never succeed as it is, such as a shared participant ID. The worker fails it at once.</summary>
    Rejected,

    /// <summary>Another worker took the request over. Nothing more may be written.</summary>
    LeaseLost
}

/// <param name="Kind">What happened to the request.</param>
/// <param name="Error">Why the request is not completed, from <see cref="PrivacyErrorText.Describe"/>. No identifiers.</param>
public sealed record PrivacyErasureOutcome(PrivacyErasureOutcomeKind Kind, string? Error = null)
{
    public static readonly PrivacyErasureOutcome Completed = new(PrivacyErasureOutcomeKind.Completed);

    public static readonly PrivacyErasureOutcome LeaseLost = new(PrivacyErasureOutcomeKind.LeaseLost);
}

/// <summary>
/// Resolves the person, runs each contributor's erase in <see cref="IPersonalDataContributor.Order"/>, records each
/// result, and checks with discovery that nothing is left before completing the request.
/// </summary>
/// <remarks>
/// <para>Contributors that already succeeded on an earlier attempt are skipped, so a retry resumes where it stopped.
/// The first failure stops the run, because later contributors, the account last of all, rely on the earlier ones.</para>
/// <para>After every contributor succeeded, discovery must count no records for the person in any area. Anonymised
/// records (usage, audit, ownership) no longer name the person, so they count zero too. The only exception is the
/// account area when the account is kept (<see cref="PrivacyScope.IncludeAccount"/> false). An area that still has
/// records gets a failed result, so the next attempt erases it again.</para>
/// </remarks>
public sealed class PrivacyErasureProcessor : IPrivacyErasureProcessor
{
    /// <summary>The account area's name, kept by a tenant-scoped erasure. See <c>MongoPersonalDataSources</c>.</summary>
    public const string AccountArea = "account";

    private readonly IPrivacyRequestRepository _repository;
    private readonly IPrivacySubjectResolver _subjectResolver;
    private readonly IReadOnlyList<IPersonalDataContributor> _contributors;
    private readonly IPersonalDataDiscovery _discovery;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<PrivacyErasureProcessor> _logger;

    public PrivacyErasureProcessor(
        IPrivacyRequestRepository repository,
        IPrivacySubjectResolver subjectResolver,
        IEnumerable<IPersonalDataContributor> contributors,
        IPersonalDataDiscovery discovery,
        TimeProvider timeProvider,
        ILogger<PrivacyErasureProcessor> logger)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _subjectResolver = subjectResolver ?? throw new ArgumentNullException(nameof(subjectResolver));
        ArgumentNullException.ThrowIfNull(contributors);
        _contributors = contributors.OrderBy(contributor => contributor.Order).ToList();
        _discovery = discovery ?? throw new ArgumentNullException(nameof(discovery));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<PrivacyErasureOutcome> ProcessAsync(PrivacyRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrEmpty(request.LeaseId))
        {
            throw new ArgumentException("The request is not claimed.", nameof(request));
        }

        var leaseId = request.LeaseId;

        // The identifiers are captured once and reused on retries, so a retry erases the same person even after
        // the account itself is gone.
        var subject = request.ResolvedSubject;
        if (subject == null)
        {
            try
            {
                subject = await _subjectResolver.ResolveAsync(request.Subject, request.Scope, cancellationToken);
            }
            catch (PrivacyRequestException exception)
            {
                return new PrivacyErasureOutcome(PrivacyErasureOutcomeKind.Rejected, PrivacyErrorText.Describe(exception));
            }

            if (!await _repository.SaveResolvedSubjectAsync(request.Id, leaseId, subject))
            {
                return PrivacyErasureOutcome.LeaseLost;
            }
        }

        var succeeded = request.Results
            .Where(result => result.Status == PrivacyContributorStatus.Succeeded)
            .Select(result => result.Name)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var contributor in _contributors)
        {
            if (succeeded.Contains(contributor.Name))
            {
                continue;
            }

            PrivacyContributorResult result;
            try
            {
                var erased = await contributor.EraseAsync(subject, request.Scope, cancellationToken);
                result = Result(contributor.Name, PrivacyContributorStatus.Succeeded, erased.ItemsAffected, null, erased.Notes);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogWarning(
                    "Privacy erasure {RequestId}: area {Area} failed with {Error}",
                    request.Id, contributor.Name, PrivacyErrorText.Describe(exception));
                result = Result(contributor.Name, PrivacyContributorStatus.Failed, 0, PrivacyErrorText.Describe(exception), []);
            }

            if (!await _repository.RecordResultAsync(request.Id, leaseId, result))
            {
                return PrivacyErasureOutcome.LeaseLost;
            }

            if (result.Status == PrivacyContributorStatus.Failed)
            {
                return new PrivacyErasureOutcome(PrivacyErasureOutcomeKind.Incomplete, result.Error);
            }
        }

        var remaining = await RemainingAreasAsync(subject, request.Scope, cancellationToken);
        if (remaining.Count > 0)
        {
            const string error = "Records were still found after erasure.";
            foreach (var area in remaining)
            {
                if (!await _repository.RecordResultAsync(request.Id, leaseId,
                        Result(area, PrivacyContributorStatus.Failed, 0, error, [])))
                {
                    return PrivacyErasureOutcome.LeaseLost;
                }
            }

            return new PrivacyErasureOutcome(PrivacyErasureOutcomeKind.Incomplete,
                $"{error} Areas: {string.Join(", ", remaining)}.");
        }

        return await _repository.CompleteAsync(request.Id, leaseId, Now())
            ? PrivacyErasureOutcome.Completed
            : PrivacyErasureOutcome.LeaseLost;
    }

    // Area names, not identifiers, so they may be stored on the request.
    private async Task<List<string>> RemainingAreasAsync(
        PrivacySubject subject, PrivacyScope scope, CancellationToken cancellationToken)
    {
        var found = await _discovery.DiscoverAsync(subject, scope, cancellationToken);
        return found
            .Where(row => row.Records > 0)
            .Where(row => scope.IncludeAccount || !string.Equals(row.Source, AccountArea, StringComparison.Ordinal))
            .Select(row => row.Source)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private PrivacyContributorResult Result(
        string name, PrivacyContributorStatus status, long items, string? error, IReadOnlyList<string> notes) => new()
    {
        Name = name,
        Status = status,
        ItemsAffected = items,
        Error = error,
        CompletedAt = Now(),
        Notes = notes.ToList()
    };

    private DateTime Now() => _timeProvider.GetUtcNow().UtcDateTime;
}
