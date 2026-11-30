using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Shared.Auth;
using Shared.Data.Models;
using Shared.Repositories;
using Shared.Utils;
using Shared.Utils.Services;

namespace Shared.Services;

/// <summary>The share setting as the owner sees it. <see cref="Secret"/> is null while sharing is off.</summary>
public record ActivationShareView(
    string ActivationId,
    string AgentName,
    string ActivationName,
    string Audience,
    IReadOnlyList<string> Domains,
    bool Enabled,
    string? Secret,
    DateTime? UpdatedAt);

/// <summary>What a matching visitor learns from a secret, and nothing else from the tenant.</summary>
public record ActivationShareResolution(string TenantId, string AgentName, string ActivationName, bool Active);

public class ActivationShareUpdate
{
    public string? Audience { get; set; }
    public List<string>? Domains { get; set; }
    public bool Enabled { get; set; }
}

public interface IActivationShareService
{
    Task<ServiceResult<ActivationShareView>> GetAsync(string tenantId, string activationId);
    Task<ServiceResult<ActivationShareView>> UpdateAsync(string tenantId, string activationId, ActivationShareUpdate update, string? actor);
    Task<ServiceResult<ActivationShareView>> ResetAsync(string tenantId, string activationId, string? actor);

    /// <summary>
    /// Resolves a secret for a visitor. <paramref name="scopeTenantId"/> limits the search to one tenant;
    /// null searches every tenant and is only passed for a SysAdmin caller.
    /// </summary>
    Task<ServiceResult<ActivationShareResolution>> ResolveAsync(string secret, string visitor, string? scopeTenantId);

    /// <summary>
    /// Admits a share visit to one activation's conversation: the secret must be live, belong to this
    /// tenant and activation, the activation must be active, and the participant must match the audience.
    /// </summary>
    Task<ServiceResult> AdmitAsync(string tenantId, string agentName, string activationName, string secret, string participantId);

    /// <summary>
    /// Admits a share visit on a route that names no activation, such as a file download: the secret
    /// must be live in this tenant and the participant must match the audience.
    /// </summary>
    Task<ServiceResult> AdmitVisitorAsync(string tenantId, string secret, string participantId);
}

public class ActivationShareService : IActivationShareService
{
    public const int MaxDomains = 20;
    private const int SecretBytes = 32;
    private const int MaxSecretLength = 128;
    private const int MaxVisitorLength = 320;
    private const string Denied = "This share link is not valid for you.";

    private static readonly Regex DomainPattern = new(
        @"^(?=.{1,253}$)[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)+$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly string[] ExistingAccessRoles =
    [
        SystemRoles.TenantParticipant,
        SystemRoles.TenantParticipantAdmin,
        SystemRoles.TenantUser,
        SystemRoles.TenantAdmin,
    ];

    private readonly IActivationRepository _activations;
    private readonly IUserRepository _users;
    private readonly IAgentRepository _agents;
    private readonly ISecureEncryptionService _encryption;
    private readonly IWebhookEventPublisher _webhookEventPublisher;
    private readonly IAuditLogService _auditLogService;
    private readonly ILogger<ActivationShareService> _logger;
    private readonly string _uniqueSecret;

    public ActivationShareService(
        IActivationRepository activations,
        IUserRepository users,
        IAgentRepository agents,
        ISecureEncryptionService encryption,
        IWebhookEventPublisher webhookEventPublisher,
        IAuditLogService auditLogService,
        IConfiguration configuration,
        ILogger<ActivationShareService> logger)
    {
        _activations = activations;
        _users = users;
        _agents = agents;
        _encryption = encryption;
        _webhookEventPublisher = webhookEventPublisher;
        _auditLogService = auditLogService;
        _logger = logger;
        _uniqueSecret = configuration["EncryptionKeys:UniqueSecrets:ActivationShareSecretKey"] ?? string.Empty;
        if (string.IsNullOrWhiteSpace(_uniqueSecret))
        {
            var baseSecret = configuration["EncryptionKeys:BaseSecret"];
            if (string.IsNullOrWhiteSpace(baseSecret))
            {
                throw new InvalidOperationException("EncryptionKeys:BaseSecret is not configured");
            }
            _uniqueSecret = baseSecret;
        }
    }

    public async Task<ServiceResult<ActivationShareView>> GetAsync(string tenantId, string activationId)
    {
        var activation = await LoadInTenantAsync(tenantId, activationId);
        if (activation == null)
        {
            return ServiceResult<ActivationShareView>.NotFound("Activation not found");
        }
        return ServiceResult<ActivationShareView>.Success(ToView(activation));
    }

    public async Task<ServiceResult<ActivationShareView>> UpdateAsync(
        string tenantId, string activationId, ActivationShareUpdate update, string? actor)
    {
        if (!ActivationShareAudience.IsValid(update.Audience))
        {
            return ServiceResult<ActivationShareView>.BadRequest(
                $"audience must be one of: {string.Join(", ", ActivationShareAudience.All)}");
        }

        var (domains, domainError) = NormalizeDomains(update.Domains);
        if (domainError != null)
        {
            return ServiceResult<ActivationShareView>.BadRequest(domainError);
        }
        if (update.Audience == ActivationShareAudience.EmailDomain && domains.Count == 0)
        {
            return ServiceResult<ActivationShareView>.BadRequest("At least one domain is required for the email-domain audience");
        }

        var activation = await LoadInTenantAsync(tenantId, activationId);
        if (activation == null)
        {
            return ServiceResult<ActivationShareView>.NotFound("Activation not found");
        }

        var share = activation.Share ?? new ActivationShare();
        share.Audience = update.Audience!;
        share.Domains = domains;
        share.Enabled = update.Enabled;
        if (!share.Enabled)
        {
            // Turning sharing off retires the link; turning it on again issues a new one.
            share.SecretHash = null;
            share.EncryptedSecret = null;
        }
        else if (string.IsNullOrEmpty(share.SecretHash))
        {
            IssueSecret(share);
        }

        return await SaveAsync(activation, share, actor, share.Enabled ? "updated" : "turned off");
    }

    public async Task<ServiceResult<ActivationShareView>> ResetAsync(string tenantId, string activationId, string? actor)
    {
        var activation = await LoadInTenantAsync(tenantId, activationId);
        if (activation == null)
        {
            return ServiceResult<ActivationShareView>.NotFound("Activation not found");
        }
        if (activation.Share is not { Enabled: true })
        {
            return ServiceResult<ActivationShareView>.BadRequest("Sharing is off for this activation");
        }

        IssueSecret(activation.Share);
        return await SaveAsync(activation, activation.Share, actor, "link reset");
    }

    public async Task<ServiceResult<ActivationShareResolution>> ResolveAsync(string secret, string visitor, string? scopeTenantId)
    {
        var activation = await FindLiveShareAsync(secret, scopeTenantId);
        if (activation == null || !await MatchesAudienceAsync(activation, visitor))
        {
            return ServiceResult<ActivationShareResolution>.Forbidden(Denied);
        }

        return ServiceResult<ActivationShareResolution>.Success(new ActivationShareResolution(
            activation.TenantId, activation.AgentName, activation.Name, activation.IsActive));
    }

    public async Task<ServiceResult> AdmitAsync(
        string tenantId, string agentName, string activationName, string secret, string participantId)
    {
        var activation = await FindLiveShareAsync(secret, tenantId);
        if (activation == null
            || !string.Equals(activation.AgentName, agentName, StringComparison.Ordinal)
            || !string.Equals(activation.Name, activationName, StringComparison.Ordinal))
        {
            return ServiceResult.Failure(Denied, StatusCode.Forbidden);
        }
        if (!activation.IsActive)
        {
            return ServiceResult.Failure("This activation is not active.", StatusCode.Forbidden);
        }
        if (!await MatchesAudienceAsync(activation, participantId))
        {
            return ServiceResult.Failure(Denied, StatusCode.Forbidden);
        }
        return ServiceResult.Success();
    }

    public async Task<ServiceResult> AdmitVisitorAsync(string tenantId, string secret, string participantId)
    {
        var activation = await FindLiveShareAsync(secret, tenantId);
        if (activation == null || !await MatchesAudienceAsync(activation, participantId))
        {
            return ServiceResult.Failure(Denied, StatusCode.Forbidden);
        }
        if (!activation.IsActive)
        {
            return ServiceResult.Failure("This activation is not active.", StatusCode.Forbidden);
        }
        return ServiceResult.Success();
    }

    internal static string HashSecret(string secret) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret))).ToLowerInvariant();

    internal static (List<string> Domains, string? Error) NormalizeDomains(IEnumerable<string>? raw)
    {
        var entries = raw?.ToList() ?? [];
        if (entries.Count > MaxDomains)
        {
            return ([], $"A share can list at most {MaxDomains} domains");
        }
        var domains = new List<string>();
        foreach (var entry in entries)
        {
            var domain = (entry ?? string.Empty).Trim().TrimStart('@').ToLowerInvariant();
            if (domain.Length == 0) continue;
            if (!DomainPattern.IsMatch(domain))
            {
                return (domains, $"'{LogSanitizer.Sanitize(entry ?? string.Empty)}' is not a valid domain");
            }
            if (!domains.Contains(domain)) domains.Add(domain);
        }
        return (domains, null);
    }

    internal static bool EmailDomainMatches(string visitor, IReadOnlyCollection<string> domains)
    {
        var at = visitor.LastIndexOf('@');
        if (at <= 0 || at == visitor.Length - 1) return false;
        var domain = visitor[(at + 1)..];
        return domains.Any(d => string.Equals(d, domain, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<AgentActivation?> FindLiveShareAsync(string secret, string? scopeTenantId)
    {
        if (string.IsNullOrWhiteSpace(secret) || secret.Length > MaxSecretLength)
        {
            return null;
        }
        var activation = await _activations.GetBySecretHashAsync(HashSecret(secret), scopeTenantId);
        if (activation?.Share is not { Enabled: true }) return null;
        if (scopeTenantId != null && !string.Equals(activation.TenantId, scopeTenantId, StringComparison.Ordinal))
        {
            return null;
        }
        return activation;
    }

    private async Task<bool> MatchesAudienceAsync(AgentActivation activation, string visitor)
    {
        if (string.IsNullOrWhiteSpace(visitor) || visitor.Length > MaxVisitorLength) return false;
        var share = activation.Share!;

        switch (share.Audience)
        {
            case ActivationShareAudience.SignedIn:
                return true;
            case ActivationShareAudience.EmailDomain:
                return EmailDomainMatches(visitor, share.Domains);
            case ActivationShareAudience.ExistingAccess:
                return await HasExistingAccessAsync(activation, visitor);
            default:
                return false;
        }
    }

    /// <summary>
    /// Narrower than tenant membership on purpose: a role outside <see cref="ExistingAccessRoles"/>
    /// keeps the member's own access, but does not count as "already has access" for a share.
    /// </summary>
    private async Task<bool> HasExistingAccessAsync(AgentActivation activation, string visitor)
    {
        var user = await _users.GetByUserIdOrEmailAsync(visitor);
        if (user == null || user.IsLockedOut) return false;
        if (user.IsSysAdmin) return true;

        var hasRole = user.TenantRoles.Any(r =>
            string.Equals(r.Tenant, activation.TenantId, StringComparison.OrdinalIgnoreCase)
            && r.IsApproved
            && r.Roles.Any(role => ExistingAccessRoles.Contains(role)));
        if (hasRole) return true;

        var agent = await _agents.GetByNameInternalAsync(activation.AgentName, activation.TenantId);
        if (agent == null) return false;

        var identities = new[] { user.UserId, user.Email }.Where(s => !string.IsNullOrEmpty(s)).ToArray();
        bool OnList(List<string> list) => list.Any(x => identities.Contains(x, StringComparer.OrdinalIgnoreCase));
        return OnList(agent.OwnerAccess) || OnList(agent.WriteAccess) || OnList(agent.ReadAccess);
    }

    private async Task<AgentActivation?> LoadInTenantAsync(string tenantId, string activationId)
    {
        var activation = await _activations.GetByIdAsync(activationId);
        if (activation == null || !string.Equals(activation.TenantId, tenantId, StringComparison.Ordinal))
        {
            return null;
        }
        return activation;
    }

    private void IssueSecret(ActivationShare share)
    {
        var secret = Base64UrlEncode(RandomNumberGenerator.GetBytes(SecretBytes));
        share.SecretHash = HashSecret(secret);
        share.EncryptedSecret = _encryption.Encrypt(secret, _uniqueSecret);
    }

    private async Task<ServiceResult<ActivationShareView>> SaveAsync(
        AgentActivation activation, ActivationShare share, string? actor, string change)
    {
        share.UpdatedAt = DateTime.UtcNow;
        share.UpdatedBy = actor;
        if (!await _activations.UpdateShareAsync(activation.Id, activation.TenantId, share))
        {
            return ServiceResult<ActivationShareView>.NotFound("Activation not found");
        }
        activation.Share = share;

        _logger.LogInformation(
            "Share for activation {ActivationId} in tenant {TenantId} {Change}",
            activation.Id, LogSanitizer.Sanitize(activation.TenantId), change);

        DomainEventEmitter.Emit(
            _webhookEventPublisher,
            _auditLogService,
            DomainEventTypes.ActivationShareChanged,
            new
            {
                tenantId = activation.TenantId,
                activationId = activation.Id,
                activationName = activation.Name,
                agentName = activation.AgentName,
                change,
                audience = share.Audience,
                domains = share.Domains,
                enabled = share.Enabled,
            },
            activation.TenantId,
            activation.Name,
            $"Share link for activation '{activation.Name}' of agent '{activation.AgentName}' was {change}.");

        return ServiceResult<ActivationShareView>.Success(ToView(activation));
    }

    private ActivationShareView ToView(AgentActivation activation)
    {
        var share = activation.Share;
        string? secret = null;
        if (share is { Enabled: true, EncryptedSecret: not null })
        {
            try
            {
                secret = _encryption.Decrypt(share.EncryptedSecret, _uniqueSecret);
            }
            catch (Exception ex)
            {
                // Any decrypt failure, from any ISecureEncryptionService, must not lock the owner out;
                // a reset issues a readable secret.
                _logger.LogWarning(ex, "Share secret for activation {ActivationId} could not be decrypted", activation.Id);
            }
        }
        return new ActivationShareView(
            activation.Id,
            activation.AgentName,
            activation.Name,
            share?.Audience ?? ActivationShareAudience.SignedIn,
            share?.Domains ?? [],
            share?.Enabled ?? false,
            secret,
            share?.UpdatedAt);
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
