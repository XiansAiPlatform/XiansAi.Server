using MongoDB.Bson;
using Shared.Configuration;
using Shared.Data.Models;
using Shared.Repositories;

namespace Shared.Services.Privacy;

/// <summary>
/// The one place privacy requests are created, so every request gets its <see cref="PrivacyRequest.SubjectHash"/> from
/// <see cref="IPrivacySubjectHasher"/> and passes the open-request check. Callers never set the hash themselves.
/// </summary>
public interface IPrivacyRequestService
{
    /// <summary>
    /// Creates and stores an erasure. It waits <see cref="PrivacyOptions.ErasureDelay"/> before the worker may run it,
    /// so the requester can cancel it first.
    /// </summary>
    /// <exception cref="ArgumentException">The subject is blank.</exception>
    /// <exception cref="PrivacyRequestConflictException">The open-request check refused the request.</exception>
    Task<PrivacyRequest> CreateErasureAsync(
        PrivacySubjectInput subject, PrivacyRequester requester, PrivacyScope scope, CancellationToken cancellationToken);

    /// <summary>
    /// Creates an export request without storing it. Exports are streamed straight to the requester and stored only
    /// after delivery, with <see cref="IPrivacyRequestRepository.RecordExportDeliveredAsync"/>.
    /// </summary>
    /// <exception cref="ArgumentException">The subject is blank.</exception>
    /// <exception cref="PrivacyRequestConflictException">The open-request check refused the request.</exception>
    Task<PrivacyRequest> NewExportAsync(
        PrivacySubjectInput subject, PrivacyRequester requester, PrivacyScope scope, CancellationToken cancellationToken);

    /// <summary>
    /// Failed erasures for operations follow-up, newest first: those covering <paramref name="tenantId"/>, or every
    /// failed erasure when it is null. They keep plain identifiers and expire 90 days after failing.
    /// </summary>
    Task<List<PrivacyRequest>> ListFailedAsync(string? tenantId, int limit);
}

/// <summary>
/// Decides whether a new request may be created while the person has other open requests. Runs before every request
/// is created or an export starts.
/// </summary>
public interface IPrivacyOpenRequestGuard
{
    /// <exception cref="PrivacyRequestConflictException">The person already has an open request that blocks this one.</exception>
    Task CheckAsync(PrivacyRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Default guard, which allows every request. Replaced by the one-open-request-per-subject guard
/// (see "One open request per subject" in docs/PRIVACY_REQUESTS.md).
/// </summary>
public sealed class AllowAllOpenRequestGuard : IPrivacyOpenRequestGuard
{
    public Task CheckAsync(PrivacyRequest request, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>A new request was refused because the person already has an open request.</summary>
/// <param name="existingRequestId">
/// The open request, or null when the caller may not see it. Callers show it only to a requester allowed to see that request.
/// </param>
/// <param name="existingStatus">The open request's status, or null when the caller may not see it.</param>
public sealed class PrivacyRequestConflictException(string? existingRequestId, PrivacyRequestStatus? existingStatus)
    : Exception("A privacy request for this person is already open.")
{
    public string? ExistingRequestId { get; } = existingRequestId;

    public PrivacyRequestStatus? ExistingStatus { get; } = existingStatus;
}

public sealed class PrivacyRequestService : IPrivacyRequestService
{
    private readonly IPrivacyRequestRepository _repository;
    private readonly IPrivacySubjectHasher _hasher;
    private readonly IPrivacyOpenRequestGuard _guard;
    private readonly PrivacyOptions _options;
    private readonly TimeProvider _timeProvider;

    public PrivacyRequestService(
        IPrivacyRequestRepository repository,
        IPrivacySubjectHasher hasher,
        IPrivacyOpenRequestGuard guard,
        PrivacyOptions options,
        TimeProvider timeProvider)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _hasher = hasher ?? throw new ArgumentNullException(nameof(hasher));
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    public async Task<PrivacyRequest> CreateErasureAsync(
        PrivacySubjectInput subject, PrivacyRequester requester, PrivacyScope scope, CancellationToken cancellationToken)
    {
        var request = await BuildAsync(PrivacyRequestType.Erasure, subject, requester, scope, cancellationToken);
        await _repository.CreateAsync(request);
        return request;
    }

    public Task<PrivacyRequest> NewExportAsync(
        PrivacySubjectInput subject, PrivacyRequester requester, PrivacyScope scope, CancellationToken cancellationToken)
    {
        return BuildAsync(PrivacyRequestType.Export, subject, requester, scope, cancellationToken);
    }

    public Task<List<PrivacyRequest>> ListFailedAsync(string? tenantId, int limit)
    {
        PrivacyRequestStatus[] failed = [PrivacyRequestStatus.Failed];
        return tenantId == null
            ? _repository.ListAllAsync(failed, limit)
            : _repository.ListByTenantAsync(tenantId, failed, limit);
    }

    private async Task<PrivacyRequest> BuildAsync(
        PrivacyRequestType type,
        PrivacySubjectInput subject,
        PrivacyRequester requester,
        PrivacyScope scope,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(requester);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(subject.Value, nameof(subject));

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var request = new PrivacyRequest
        {
            Id = ObjectId.GenerateNewId().ToString(),
            Type = type,
            Status = PrivacyRequestStatus.Pending,
            // Copies, so the caller's objects never change with the stored request.
            Subject = new PrivacySubjectInput { Kind = subject.Kind, Value = subject.Value.Trim() },
            Scope = new PrivacyScope
            {
                TenantIds = scope.TenantIds.ToList(),
                AllTenants = scope.AllTenants,
                IncludeAccount = scope.IncludeAccount
            },
            RequestedBy = new PrivacyRequester
            {
                UserId = requester.UserId,
                UserHash = requester.UserHash,
                ActorType = requester.ActorType
            },
            SubjectHash = await _hasher.HashAsync(subject, cancellationToken),
            CreatedAt = now,
            RunAfter = type == PrivacyRequestType.Erasure ? now.Add(_options.ErasureDelay) : now
        };

        // The open-request check. The default guard allows everything; the one-open-request-per-subject guard
        // replaces it, so nothing else here changes.
        await _guard.CheckAsync(request, cancellationToken);

        return request;
    }
}
