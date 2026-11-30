using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using Features.AdminApi.Auth;
using Shared.Auth;
using Shared.Services;
using Shared.Utils.Services;

namespace Features.AdminApi.Endpoints;

/// <summary>
/// AdminApi endpoints for an activation's share link, and for resolving a link secret on behalf of a
/// signed-in visitor. Agent Studio calls these with its service key; it gates who may change a share
/// (owner, Tenant Admin, or SysAdmin) before calling, as it does for the agent access lists.
/// </summary>
public static class AdminActivationShareEndpoints
{
    public class ShareUpdateRequest
    {
        [Required]
        public required string Audience { get; set; }

        [MaxLength(ActivationShareService.MaxDomains)]
        public List<string>? Domains { get; set; }

        public bool Enabled { get; set; }
    }

    public class ShareResolveRequest
    {
        [Required]
        [StringLength(128, MinimumLength = 1)]
        public required string Secret { get; set; }

        /// <summary>The signed-in visitor's email, as Studio also sends it in <c>X-On-Behalf-Of</c>.</summary>
        [Required]
        [StringLength(200, MinimumLength = 1)]
        public required string Visitor { get; set; }
    }

    public static void MapAdminActivationShareEndpoints(this RouteGroupBuilder adminApiGroup)
    {
        var shareGroup = adminApiGroup.MapGroup("/tenants/{tenantId}/agentActivations/{activationId}/share")
            .WithTags("AdminAPI - Activation Share")
            .RequireAuthorization("AdminEndpointAuthPolicy")
            .AddEndpointFilter<TenantRouteScopeFilter>()
            .AddEndpointFilter<ShareVisitorDenyFilter>()
            .EnforceCapabilities();

        shareGroup.MapGet("", async (
            string tenantId,
            string activationId,
            [FromServices] IActivationShareService shareService) =>
        {
            var result = await shareService.GetAsync(tenantId, activationId);
            return result.ToHttpResult();
        })
        .WithName("GetActivationShare")
        .RequireCapability(CapabilityActions.TenantActivationShareAccess)
        .WithSummary("Read an activation's share setting and current link secret");

        shareGroup.MapPut("", async (
            string tenantId,
            string activationId,
            [FromBody] ShareUpdateRequest request,
            [FromServices] IActivationShareService shareService,
            [FromServices] ITenantContext tenantContext) =>
        {
            var result = await shareService.UpdateAsync(
                tenantId,
                activationId,
                new ActivationShareUpdate { Audience = request.Audience, Domains = request.Domains, Enabled = request.Enabled },
                tenantContext.ParticipantId);
            return result.ToHttpResult();
        })
        .WithName("UpdateActivationShare")
        .RequireCapability(CapabilityActions.TenantActivationShareAccess)
        .WithSummary("Turn an activation's share on or off and set its audience");

        shareGroup.MapPost("/reset", async (
            string tenantId,
            string activationId,
            [FromServices] IActivationShareService shareService,
            [FromServices] ITenantContext tenantContext) =>
        {
            var result = await shareService.ResetAsync(tenantId, activationId, tenantContext.ParticipantId);
            return result.ToHttpResult();
        })
        .WithName("ResetActivationShare")
        .RequireCapability(CapabilityActions.TenantActivationShareAccess)
        .WithSummary("Replace an activation's share link secret");

        var resolveGroup = adminApiGroup.MapGroup("/shares")
            .WithTags("AdminAPI - Activation Share")
            .RequireAuthorization("AdminEndpointAuthPolicy")
            .EnforceCapabilities();

        resolveGroup.MapPost("/resolve", async (
            [FromBody] ShareResolveRequest request,
            [FromServices] IActivationShareService shareService,
            [FromServices] ITenantContext tenantContext,
            HttpContext httpContext) =>
        {
            // Admission later checks X-On-Behalf-Of, so a resolve for anyone else, or for a header value
            // the binder rejected, would not match the visit.
            var sentOnBehalfOf = !string.IsNullOrWhiteSpace(httpContext.Request.Headers["X-On-Behalf-Of"].FirstOrDefault());
            var rejectedOnBehalfOf = sentOnBehalfOf
                && tenantContext.UserType == UserType.UserApiKey
                && string.IsNullOrEmpty(tenantContext.OnBehalfOf);
            if (rejectedOnBehalfOf
                || (!string.IsNullOrEmpty(tenantContext.OnBehalfOf)
                    && !string.Equals(tenantContext.OnBehalfOf, request.Visitor, StringComparison.OrdinalIgnoreCase)))
            {
                return Results.Json(new { message = "This share link is not valid for you." }, statusCode: StatusCodes.Status403Forbidden);
            }
            // A SysAdmin key may resolve a link from any tenant; any other key only its own tenant's links.
            var scopeTenantId = tenantContext.UserRoles.Contains(SystemRoles.SysAdmin) ? null : tenantContext.TenantId;
            var result = await shareService.ResolveAsync(request.Secret, request.Visitor, scopeTenantId);
            return result.ToHttpResult();
        })
        .WithName("ResolveActivationShare")
        .RequireCapability(CapabilityActions.SharesResolve)
        .WithSummary("Resolve a share link secret for a signed-in visitor");
    }
}
