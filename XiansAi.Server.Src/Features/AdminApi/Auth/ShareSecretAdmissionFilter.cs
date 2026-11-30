using Features.AdminApi.Endpoints;
using Shared.Auth;
using Shared.Services;
using Shared.Utils;

namespace Features.AdminApi.Auth;

/// <summary>
/// Admits a share visit on a messaging route. It runs only when the request carries
/// <c>X-Share-Secret</c>; any other request goes through unchanged. With the header, the secret must
/// be live for this tenant and for the activation the request names, the activation must be active,
/// and the participant must be the <c>X-On-Behalf-Of</c> identity and match the share's audience.
/// The filter runs before the handler, so a denied <c>/listen</c> creates no thread and a denied
/// delete removes nothing. On <c>/files/{fileId}</c> the file must also belong to the visitor.
/// With the header, only the routes a share visit uses are reachable; every other messaging route is
/// denied, because the filter cannot check a target it does not read.
/// </summary>
public class ShareSecretAdmissionFilter : IEndpointFilter
{
    public const string HeaderName = "X-Share-Secret";

    internal const string FileDownloadEndpoint = "DownloadMessageFileForAdminApi";

    /// <summary>Endpoint names whose target is the send body or the agentName, activationName and participantId query.</summary>
    internal static readonly IReadOnlySet<string> ShareVisitEndpoints = new HashSet<string>(StringComparer.Ordinal)
    {
        "ListenToAgentActivationMessagesForAdminApi",
        "SendMessageForAdminApi",
        "SendFileMessageForAdminApi",
        "GetTopicsForAdminApi",
        "GetHistoryForAdminApi",
        "DeleteMessagesByTopicForAdminApi",
    };

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var secret = http.Request.Headers[HeaderName].FirstOrDefault();
        if (string.IsNullOrEmpty(secret))
        {
            return await next(context);
        }

        var tenantContext = http.RequestServices.GetRequiredService<ITenantContext>();
        var shareService = http.RequestServices.GetRequiredService<IActivationShareService>();
        var logger = http.RequestServices.GetRequiredService<ILogger<ShareSecretAdmissionFilter>>();

        var tenantId = http.Request.RouteValues["tenantId"]?.ToString();
        // Lowercased the way the messaging handlers lowercase participantId, because file ownership
        // compares the stored participant id ordinally. Audience checks downstream ignore case anyway.
        var visitor = tenantContext.OnBehalfOf?.ToLowerInvariant();
        if (string.IsNullOrEmpty(tenantId) || string.IsNullOrEmpty(visitor))
        {
            return Deny(logger, tenantId, "no tenant or no on-behalf-of identity");
        }

        var endpointName = http.GetEndpoint()?.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName;
        if (endpointName == FileDownloadEndpoint)
        {
            var fileId = http.Request.RouteValues["fileId"]?.ToString();
            if (string.IsNullOrEmpty(fileId))
            {
                return Deny(logger, tenantId, "file download names no file");
            }
            var visit = await shareService.AdmitVisitorAsync(tenantId, secret, visitor);
            if (!visit.IsSuccess)
            {
                return Deny(logger, tenantId, "share not admitted for file download");
            }
            var fileStorage = http.RequestServices.GetRequiredService<IMessageFileStorage>();
            var owned = await fileStorage.ResolveReferenceAsync(tenantId, visitor, fileId, http.RequestAborted);
            if (owned == null)
            {
                return Deny(logger, tenantId, "file is not the visitor's");
            }
            return await next(context);
        }
        if (endpointName == null || !ShareVisitEndpoints.Contains(endpointName))
        {
            return Deny(logger, tenantId, "route is not part of a share visit");
        }

        var (agentName, activationName, participantId) = ReadTarget(context);
        if (string.IsNullOrEmpty(agentName) || string.IsNullOrEmpty(activationName) || string.IsNullOrEmpty(participantId))
        {
            return Deny(logger, tenantId, "request names no activation or participant");
        }
        if (!string.Equals(participantId, visitor, StringComparison.OrdinalIgnoreCase))
        {
            return Deny(logger, tenantId, "participant is not the on-behalf-of identity");
        }

        var admitted = await shareService.AdmitAsync(tenantId, agentName, activationName, secret, visitor);
        if (!admitted.IsSuccess)
        {
            return Deny(logger, tenantId, "share not admitted");
        }
        return await next(context);
    }

    private static (string? AgentName, string? ActivationName, string? ParticipantId) ReadTarget(
        EndpointFilterInvocationContext context)
    {
        foreach (var argument in context.Arguments)
        {
            switch (argument)
            {
                case AdminSendMessageRequest send:
                    return (send.AgentName, send.ActivationName, send.ParticipantId);
                case AdminSendFileMessageRequest file:
                    return (file.AgentName, file.ActivationName, file.ParticipantId);
            }
        }

        var query = context.HttpContext.Request.Query;
        return (query["agentName"].FirstOrDefault(), query["activationName"].FirstOrDefault(), query["participantId"].FirstOrDefault());
    }

    private static IResult Deny(ILogger logger, string? tenantId, string reason)
    {
        logger.LogInformation("Share visit denied in tenant {TenantId}: {Reason}", LogSanitizer.Sanitize(tenantId ?? string.Empty), reason);
        return Results.Json(new { message = "This share link is not valid for you." }, statusCode: StatusCodes.Status403Forbidden);
    }
}
