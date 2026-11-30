using Features.AppsApi.Models;
using Features.AppsApi.Handlers;
using Shared.Data.Models;
using Features.UserApi.Services;
using Shared.Repositories;
using Shared.Auth;

namespace Features.AppsApi.Services;

/// <summary>
/// Background service that routes outgoing messages from agents to external platforms (Slack, Teams, etc.)
/// Subscribes to message events and delivers them to the appropriate platform via webhook handlers.
/// </summary>
public class AppMessageRouterService : BackgroundService
{
    /// <summary>Platforms that outbound routing supports; single source of truth for validation and dispatch.</summary>
    private static readonly HashSet<string> SupportedPlatforms =
        new(StringComparer.OrdinalIgnoreCase) { "slack", "msteams" };

    private readonly ILogger<AppMessageRouterService> _logger;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IMessageEventPublisher _messageEventPublisher;
    // Never disposed. A host can call StopAsync again after Dispose, and this source has no
    // timer, link or wait handle to release, so cancelling it must stay safe at any time.
    private readonly CancellationTokenSource _routingCts = new();

    public AppMessageRouterService(
        ILogger<AppMessageRouterService> logger,
        IServiceScopeFactory scopeFactory,
        IMessageEventPublisher messageEventPublisher)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _messageEventPublisher = messageEventPublisher ?? throw new ArgumentNullException(nameof(messageEventPublisher));
    }

    /// <summary>
    /// Subscribes before <c>base.StartAsync</c> because .NET 10 runs all of <see cref="ExecuteAsync"/>
    /// on the thread pool; subscribing there would drop messages published right after startup.
    /// </summary>
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _messageEventPublisher.MessageReceived += HandleMessageReceivedAsync;
        _logger.LogInformation("App Message Router Service started - listening for outgoing messages");

        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _messageEventPublisher.MessageReceived -= HandleMessageReceivedAsync;
        _routingCts.Cancel();

        await base.StopAsync(cancellationToken);
    }

    public override void Dispose()
    {
        _messageEventPublisher.MessageReceived -= HandleMessageReceivedAsync;
        _routingCts.Cancel();
        base.Dispose();
        GC.SuppressFinalize(this);
    }

    private Task HandleMessageReceivedAsync(MessageStreamEvent messageEvent) =>
        RouteMessageAsync(messageEvent, _routingCts.Token);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // Keep the service running; routing is driven by the subscription made in StartAsync.
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("App Message Router Service is stopping");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Fatal error in App Message Router Service");
            throw;
        }
    }

    private async Task RouteMessageAsync(MessageStreamEvent messageEvent, CancellationToken cancellationToken)
    {
        try
        {
            var message = messageEvent.Message;

            // Only process outgoing messages
            if (message.Direction != MessageDirection.Outgoing)
            {
                return;
            }

            // File attachments are Studio-only in v1; do not push JSON file refs into Slack/Teams.
            if (message.MessageType == MessageType.File)
            {
                _logger.LogInformation("Skipping app-channel routing for File message {MessageId}", message.Id);
                return;
            }

            // Check if message is from an app integration (origin format: "app:{platformId}:{integrationId}")
            if (string.IsNullOrEmpty(message.Origin) || (!message.Origin.StartsWith("app:") && !message.Origin.Equals("agent-initiated")))
            {
                return; // Not an app-routed message
            }

            // Validate the format before creating a DI scope or touching the database.
            var isAgentInitiated = message.Origin.Equals("agent-initiated");
            string platformId, integrationId;

            if (isAgentInitiated)
            {
                // Scope must be "{platformId}:{activationName}" for a supported platform; otherwise
                // this is a plain web-chat/task/topic message that is not app-routed.
                var originScopeParts = (message.Scope ?? string.Empty).Split(':', 2);
                if (originScopeParts.Length != 2 ||
                    string.IsNullOrWhiteSpace(originScopeParts[0]) ||
                    string.IsNullOrWhiteSpace(originScopeParts[1]) ||
                    !SupportedPlatforms.Contains(originScopeParts[0].Trim()))
                {
                    _logger.LogDebug("Skipping app-channel routing for agent-initiated message {MessageId}: scope is not an app target", message.Id);
                    return;
                }

                platformId = originScopeParts[0].Trim();
                integrationId = originScopeParts[1].Trim();
            }
            else
            {
                var originParts = message.Origin.Split(':');
                if (originParts.Length != 3)
                {
                    _logger.LogWarning("Invalid app origin format: {Origin}", message.Origin);
                    return;
                }

                platformId = originParts[1];
                integrationId = originParts[2];
            }

            // Create a scope to resolve scoped services
            using var scope = _scopeFactory.CreateScope();
            var tenantContext = scope.ServiceProvider.GetRequiredService<ITenantContext>();
            var appIntegrationRepository = scope.ServiceProvider.GetRequiredService<IAppIntegrationRepository>();

            if (isAgentInitiated)
            {
                List<AppIntegration> appIntegrations = await appIntegrationRepository.GetByActivationAsync(message.TenantId, integrationId);
                if (
                    appIntegrations != null &&
                    appIntegrations.Any() &&
                    appIntegrations.Any(x => x.PlatformId.Equals(platformId, StringComparison.OrdinalIgnoreCase) && x.IsEnabled))
                {
                    integrationId = appIntegrations.First(x => x.PlatformId.Equals(platformId, StringComparison.OrdinalIgnoreCase) && x.IsEnabled).Id;
                }
            }

            _logger.LogInformation("Routing outgoing message to {Platform} integration {IntegrationId}",
                platformId, integrationId);


            // Load integration
            var integration = await appIntegrationRepository.GetByIdAsync(integrationId);
            if (integration == null)
            {
                _logger.LogWarning("Integration {IntegrationId} not found", integrationId);
                return;
            }

            if (!integration.IsEnabled)
            {
                _logger.LogWarning("Integration {IntegrationId} is disabled", integrationId);
                return;
            }

            // Set tenant context from integration
            tenantContext.TenantId = integration.TenantId;
            tenantContext.LoggedInUser = "app:router";

            // Route to platform-specific handler
            await RouteByPlatformAsync(platformId, integration, message, scope, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error routing outgoing message");
        }
    }

    private async Task RouteByPlatformAsync(
        string platformId,
        AppIntegration integration,
        ConversationMessage message,
        IServiceScope scope,
        CancellationToken cancellationToken)
    {
        switch (platformId.ToLowerInvariant())
        {
            case "slack":
                var slackHandler = scope.ServiceProvider.GetRequiredService<ISlackWebhookHandler>();
                await slackHandler.SendMessageToSlackAsync(integration, message, cancellationToken);
                break;

            case "msteams":
                var teamsHandler = scope.ServiceProvider.GetRequiredService<ITeamsWebhookHandler>();
                await teamsHandler.SendMessageToTeamsAsync(integration, message, cancellationToken);
                break;

            default:
                _logger.LogWarning("Unsupported platform for outbound routing: {Platform}", platformId);
                break;
        }
    }
}
