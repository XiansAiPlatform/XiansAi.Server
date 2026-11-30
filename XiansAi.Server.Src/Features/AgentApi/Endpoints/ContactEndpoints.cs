using Microsoft.AspNetCore.Mvc;
using Features.AgentApi.Auth;
using Shared.Auth;
using Shared.Services;
using Shared.Utils.Services;

namespace Features.AgentApi.Endpoints;

/// <summary>An email for every contact of the calling agent's tenant.</summary>
public sealed record ContactEmailRequest(string? Subject, string? Body);

/// <summary>
/// Lets agents reach the people of their tenant (Agent Studio → Contacts), e.g. when a plugin run fails.
/// </summary>
public static class ContactEndpoints
{
    public static void MapContactEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/agent/contacts")
            .WithTags("AgentAPI - Contacts")
            .RequiresCertificate();

        group.MapPost("/email", async (
            [FromBody] ContactEmailRequest request,
            [FromServices] ITenantContext tenantContext,
            [FromServices] IContactService contactService,
            CancellationToken cancellationToken) =>
        {
            // Always the authenticated tenant (certificate, or a matching X-Tenant-Id), never one
            // from the body, so an agent can only email its own tenant's contacts.
            var result = await contactService.NotifyAllAsync(tenantContext.TenantId,
                request.Subject ?? "", request.Body ?? "", cancellationToken);
            return result.IsSuccess
                ? Results.Ok(new { recipients = result.Data })
                : result.ToHttpResult();
        })
        .WithName("SendContactEmail")
        .Produces(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status500InternalServerError)
        .WithSummary("Email the tenant's contacts")
        .WithDescription("Sends the given subject and plain-text body to every contact of the calling agent's tenant, " +
                         "one email each. Returns how many contacts were emailed (0 when the tenant has no contacts or no email server).");
    }
}
