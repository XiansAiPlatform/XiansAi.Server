using Shared.Configuration;

namespace Features.AdminApi.Auth;

/// <summary>
/// Answers <c>404</c> on the privacy request routes while <c>Privacy:Enabled</c> is false, so a deployment without
/// privacy requests looks as if the routes do not exist. Its services are not registered then, so this runs first.
/// </summary>
public sealed class PrivacyEnabledFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var options = context.HttpContext.RequestServices.GetService<PrivacyOptions>();
        if (options is not { Enabled: true })
        {
            return Results.NotFound();
        }

        return await next(context);
    }
}
