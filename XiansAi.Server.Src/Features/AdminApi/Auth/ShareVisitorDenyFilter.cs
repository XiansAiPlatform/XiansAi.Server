using Shared.Auth;
using Shared.Data.Models;
using Shared.Repositories;
using Shared.Utils;

namespace Features.AdminApi.Auth;

/// <summary>
/// Turns away a share-only visitor on the management routes (knowledge, schedules, activations,
/// deployments, access lists, ownership, health checks, and shares). It runs only when an API-key caller opts in with
/// <c>X-Enforce-On-Behalf-Of: true</c>, which Agent Studio sends for its signed-in users. It then
/// denies the request unless the <c>X-On-Behalf-Of</c> user is a SysAdmin or holds an approved role
/// in the route tenant. It never grants anything, and clients that do not opt in are unchanged,
/// because for them <c>X-On-Behalf-Of</c> stays an attribution label.
/// <para>
/// Groups deliberately left without it, so a new group must be placed in one of these lists:
/// messaging, because a share visitor uses it and <see cref="ShareSecretAdmissionFilter"/> guards it;
/// routes with no tenant in the path (<c>/users</c>, <c>/tenants</c>, <c>/participants</c>,
/// <c>/shares/resolve</c>, <c>/platform/audit-logs</c>, bootstrap, templates, secrets, integration
/// metadata, admin console), because the
/// filter denies a request it cannot place in a tenant and Studio calls some of them for every
/// signed-in user; and the tenant groups that are not settings of an activation or its agent
/// (users, contacts, API keys and certificates, tenant SMTP, Temporal and OIDC config, webhooks and
/// integrations, audit logs, logs, stats, metrics, data, feedback, tasks, workflows, worker
/// deployments, heartbeat). Those are outside AC7 of #179, and a share-only visitor never reaches
/// them through Studio, whose tenant routes require a membership.
/// </para>
/// </summary>
public class ShareVisitorDenyFilter : IEndpointFilter
{
    public const string HeaderName = "X-Enforce-On-Behalf-Of";

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (!IsOptedIn(http.Request))
        {
            return await next(context);
        }

        var tenantContext = http.RequestServices.GetRequiredService<ITenantContext>();
        if (tenantContext.UserType != UserType.UserApiKey)
        {
            return await next(context);
        }

        var logger = http.RequestServices.GetRequiredService<ILogger<ShareVisitorDenyFilter>>();
        var tenantId = http.Request.RouteValues["tenantId"]?.ToString();
        var identity = tenantContext.OnBehalfOf;
        if (string.IsNullOrEmpty(tenantId) || string.IsNullOrEmpty(identity))
        {
            return Deny(logger, tenantId, "no tenant or no valid on-behalf-of identity");
        }

        var users = http.RequestServices.GetRequiredService<IUserRepository>();
        var user = await users.GetByUserIdOrEmailAsync(identity);
        if (user != null && !user.IsLockedOut && (user.IsSysAdmin || IsApprovedMember(user, tenantId)))
        {
            return await next(context);
        }
        return Deny(logger, tenantId, "on-behalf-of user has no role in the tenant");
    }

    internal static bool IsOptedIn(HttpRequest request) =>
        string.Equals(request.Headers[HeaderName].FirstOrDefault(), "true", StringComparison.OrdinalIgnoreCase);

    internal static bool IsApprovedMember(User user, string tenantId) =>
        user.TenantRoles.Any(r =>
            string.Equals(r.Tenant, tenantId, StringComparison.OrdinalIgnoreCase)
            && r.IsApproved
            && r.Roles.Count > 0);

    private static IResult Deny(ILogger logger, string? tenantId, string reason)
    {
        logger.LogInformation("Opted-in request denied in tenant {TenantId}: {Reason}", LogSanitizer.Sanitize(tenantId ?? string.Empty), reason);
        return Results.Json(new { message = "You do not have access to this tenant." }, statusCode: StatusCodes.Status403Forbidden);
    }
}
