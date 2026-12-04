using Shared.Data.Models;
using Shared.Repositories;

namespace Shared.Services.Privacy;

/// <summary>
/// Works out who is asking for a privacy request and what they may cover. The requester is the identity in the
/// <c>X-On-Behalf-Of</c> header (see <c>AdminOnBehalfOfBinder</c>).
/// </summary>
/// <remarks>
/// <list type="table">
/// <listheader><term>Requester</term><description>Scope</description></listheader>
/// <item><term>The person themselves (<c>Self</c>)</term><description>All tenants; an erasure deletes the account</description></item>
/// <item><term><c>SysAdmin</c></term><description>All tenants; an erasure deletes the account</description></item>
/// <item><term><c>TenantAdmin</c></term><description>Only the requested tenants, each of which they administer; the account is kept</description></item>
/// </list>
/// Anyone else is refused.
/// </remarks>
public interface IPrivacyAccessResolver
{
    /// <param name="onBehalfOf">The requester's user ID or email, from <c>X-On-Behalf-Of</c>.</param>
    /// <param name="subject">The person the request is about.</param>
    /// <param name="tenantIds">The tenants asked for. Required for a tenant admin; kept for listing otherwise.</param>
    /// <param name="cancellationToken">Cancels the lookups.</param>
    Task<PrivacyAccess> ResolveAsync(
        string? onBehalfOf, PrivacySubjectInput subject, IReadOnlyCollection<string>? tenantIds, CancellationToken cancellationToken);
}

public enum PrivacyAccessOutcome
{
    /// <summary>The request may go ahead, with <see cref="PrivacyAccess.Requester"/> and <see cref="PrivacyAccess.Scope"/>.</summary>
    Allowed,

    /// <summary>The requester may not make this request. Endpoints answer <c>403</c>.</summary>
    Forbidden,

    /// <summary>The request is malformed, such as a blank subject. Endpoints answer <c>400</c>.</summary>
    Invalid
}

/// <param name="Outcome">Whether the request may go ahead.</param>
/// <param name="Requester">The requester to store on the request, when allowed.</param>
/// <param name="Scope">What the request may cover, when allowed.</param>
/// <param name="Reason">Why the request was refused. Contains no identifiers, so it may be logged or returned.</param>
public sealed record PrivacyAccess(PrivacyAccessOutcome Outcome, PrivacyRequester? Requester, PrivacyScope? Scope, string? Reason)
{
    public static PrivacyAccess Forbidden(string reason) => new(PrivacyAccessOutcome.Forbidden, null, null, reason);

    public static PrivacyAccess Invalid(string reason) => new(PrivacyAccessOutcome.Invalid, null, null, reason);
}

public sealed class PrivacyAccessResolver : IPrivacyAccessResolver
{
    private readonly IUserRepository _userRepository;
    private readonly IPrivacySubjectResolver _subjectResolver;
    private readonly IPseudonymiser _pseudonymiser;

    public PrivacyAccessResolver(
        IUserRepository userRepository, IPrivacySubjectResolver subjectResolver, IPseudonymiser pseudonymiser)
    {
        _userRepository = userRepository ?? throw new ArgumentNullException(nameof(userRepository));
        _subjectResolver = subjectResolver ?? throw new ArgumentNullException(nameof(subjectResolver));
        _pseudonymiser = pseudonymiser ?? throw new ArgumentNullException(nameof(pseudonymiser));
    }

    public async Task<PrivacyAccess> ResolveAsync(
        string? onBehalfOf, PrivacySubjectInput subject, IReadOnlyCollection<string>? tenantIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subject);
        if (string.IsNullOrWhiteSpace(subject.Value))
        {
            return PrivacyAccess.Invalid("The subject is required.");
        }

        if (string.IsNullOrWhiteSpace(onBehalfOf))
        {
            return PrivacyAccess.Forbidden("The requester is not known.");
        }

        var user = await _userRepository.GetByUserIdOrEmailAsync(onBehalfOf.Trim());
        if (user == null || user.IsLockedOut)
        {
            return PrivacyAccess.Forbidden("The requester is not known.");
        }

        var tenants = (tenantIds ?? [])
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();

        // The person is matched by their key, the same one the subject hash uses, so naming oneself by email or by user
        // ID both count as a request about oneself.
        var requesterKey = await _subjectResolver.ResolveKeyAsync(
            new PrivacySubjectInput { Kind = PrivacySubjectKind.UserId, Value = user.UserId }, cancellationToken);
        var subjectKey = await _subjectResolver.ResolveKeyAsync(subject, cancellationToken);

        if (string.Equals(requesterKey, subjectKey, StringComparison.Ordinal))
        {
            return Allowed(user, PrivacyActorType.Self, AllTenants(tenants));
        }

        if (user.IsSysAdmin)
        {
            return Allowed(user, PrivacyActorType.SysAdmin, AllTenants(tenants));
        }

        if (tenants.Count == 0)
        {
            return IsTenantAdminAnywhere(user)
                ? PrivacyAccess.Invalid("A tenant admin must name the tenants the request covers.")
                : PrivacyAccess.Forbidden("Only the person, a system admin or a tenant admin can make this request.");
        }

        if (tenants.All(tenant => IsTenantAdmin(user, tenant)))
        {
            return Allowed(user, PrivacyActorType.TenantAdmin,
                new PrivacyScope { TenantIds = tenants, AllTenants = false, IncludeAccount = false });
        }

        return PrivacyAccess.Forbidden("The requester is not a tenant admin of every requested tenant.");
    }

    private PrivacyAccess Allowed(User user, PrivacyActorType actor, PrivacyScope scope)
    {
        var requester = new PrivacyRequester
        {
            UserId = user.UserId,
            UserHash = _pseudonymiser.Pseudonymise(user.UserId),
            ActorType = actor
        };
        return new PrivacyAccess(PrivacyAccessOutcome.Allowed, requester, scope, null);
    }

    // The tenants asked for are kept on the request, so it shows in those tenants' request lists.
    private static PrivacyScope AllTenants(List<string> tenants) =>
        new() { TenantIds = tenants, AllTenants = true, IncludeAccount = true };

    private static bool IsTenantAdmin(User user, string tenantId) =>
        user.TenantRoles.Any(role =>
            string.Equals(role.Tenant, tenantId, StringComparison.OrdinalIgnoreCase)
            && role.IsApproved
            && role.Roles.Contains(SystemRoles.TenantAdmin));

    private static bool IsTenantAdminAnywhere(User user) =>
        user.TenantRoles.Any(role => role.IsApproved && role.Roles.Contains(SystemRoles.TenantAdmin));
}
