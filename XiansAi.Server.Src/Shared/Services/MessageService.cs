using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Shared.Auth;
using Shared.Data.Models;
using Shared.Repositories;
using Shared.Utils;
using Shared.Utils.Services;

namespace Shared.Services;

public class ChatOrDataRequest
{
    private string? _workflowType;
    private string _participantId = string.Empty;
    
    public string? Workflow { get; set; }
    
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public MessageType? Type { get; set; }
    public string? RequestId { get; set; }
    
    // unique identifier for the participant, used to identify the participant in the message thread
    // Automatically normalized to lowercase for consistency (especially important for emails)
    public required string ParticipantId 
    { 
        get => _participantId;
        set => _participantId = value?.ToLowerInvariant() ?? string.Empty;
    }

    // unique identifier for the agent's workflow, used to identify the workflow in the message thread
    public string? WorkflowId { get; set; }

    /// <summary>
    /// The workflow id whose activation is validated, when it is not <see cref="WorkflowId"/> itself:
    /// a builtin webhook call runs in a workflow of its own (keyed by its request ID) under its
    /// connection's activation. Set only by server code; never read from a request body.
    /// </summary>
    [JsonIgnore]
    public string? ActivationWorkflowId { get; set; }

    // Scope for the message, used to identify the scope of the message thread
    public string? Scope { get; set; }

    // Hint for the agent to use when processing the message
    public string? Hint { get; set; }

    // Task identifier for the agent to track task execution
    public string? TaskId { get; set; }

    public string? WorkflowType 
    { 
        get 
        {
            if (!string.IsNullOrEmpty(_workflowType))
            {
                return _workflowType;
            }

            if (!string.IsNullOrEmpty(WorkflowId))
            {
                return WorkflowIdentifier.GetWorkflowType(WorkflowId);
            }

            if (!string.IsNullOrEmpty(Workflow))
            {
                return WorkflowIdentifier.GetWorkflowType(Workflow);
            }

            throw new InvalidOperationException("Unable to determine WorkflowType from WorkflowType or WorkflowId");
        }
        set 
        {
            _workflowType = value;
        }
    }
    
    public string GetAgent(ITenantContext tenantContext)
    { 
        var workflow = WorkflowId ?? WorkflowType ?? throw new Exception("WorkflowId or WorkflowType is required");
        return new WorkflowIdentifier(workflow, tenantContext).AgentName;
    }
    
    public object? Data { get; set; }
    public string? Text { get; set; }
    //public string? ThreadId { get; set; }
    public string? Authorization { get; set; }
    public string? Origin { get; set; }

    /// <summary>
    /// Optional key-value metadata (e.g. inbound HTTP headers for webhooks).
    /// </summary>
    public Dictionary<string, string>? Metadata { get; set; }
}

/// <summary>
/// One tool call an agent made, stored so the agent can replay it on a later turn.
/// Storing the same <see cref="CallId"/> again in the same thread replaces the record.
/// </summary>
public class ToolCallRequest
{
    private string _participantId = string.Empty;

    public string? WorkflowId { get; set; }
    public string? WorkflowType { get; set; }

    // Normalized to lowercase, as on every other message request.
    public string ParticipantId
    {
        get => _participantId;
        set => _participantId = value?.ToLowerInvariant() ?? string.Empty;
    }

    public string? Scope { get; set; }
    public string? CallId { get; set; }
    public string? ToolName { get; set; }
    public JsonElement? Arguments { get; set; }
    public JsonElement? Result { get; set; }
}

public class HandoffRequest
{
    private string _participantId = string.Empty;
    
    public required string TargetWorkflowId { get; set; }
    public required string TargetWorkflowType { get; set; }
    public required string SourceAgent { get; set; }
    public required string SourceWorkflowType { get; set; }
    public required string SourceWorkflowId { get; set; }
    public required string ThreadId { get; set; }
    
    // Automatically normalized to lowercase for consistency (especially important for emails)
    public required string ParticipantId 
    { 
        get => _participantId;
        set => _participantId = value?.ToLowerInvariant() ?? string.Empty;
    }
    public string? Scope { get; set; }
    public required string Text { get; set; }
    public object? Data { get; set; }
    public string? Authorization { get; set; }
}


public interface IMessageService
{
    Task<ServiceResult<string>> ProcessIncomingMessage(ChatOrDataRequest request, MessageType messageType);
    Task<ServiceResult<string>> ProcessOutgoingMessage(ChatOrDataRequest request, MessageType messageType);
    /// <summary>
    /// Stores a tool-call record in the participant's thread, replacing any record with the same
    /// call id there. Returns the thread id. The record is visible only to agents that ask for it.
    /// </summary>
    Task<ServiceResult<string>> ProcessToolCallAsync(ToolCallRequest request);
    Task<ServiceResult<string>> ProcessHandoff(HandoffRequest request);
    /// <summary>
    /// History for a workflow and participant. <paramref name="includeTypes"/> names the message types to
    /// return; null returns every type except <see cref="MessageType.ToolCall"/>.
    /// </summary>
    Task<ServiceResult<List<ConversationMessageDto>>> GetThreadHistoryAsync(string workflowId, string participantId, int page, int pageSize, string? scope, IReadOnlyCollection<MessageType>? includeTypes = null, string sortOrder = "desc");
    /// <summary>
    /// History for a thread. <paramref name="includeTypes"/> names the message types to return; null
    /// returns every type except <see cref="MessageType.ToolCall"/>.
    /// </summary>
    Task<ServiceResult<List<ConversationMessageDto>>> GetThreadHistoryAsync(string threadId, int page, int pageSize, string? scope = null, IReadOnlyCollection<MessageType>? includeTypes = null);
    Task<ServiceResult<bool>> DeleteThreadAsync(string workflowId, string participantId);
    Task<ServiceResult<bool>> DeleteMessagesByTopicAsync(string workflowId, string participantId, string? topic);
    Task<ServiceResult<string?>> GetLastTaskIdAsync(string workflowId, string participantId, string? scope = null);
    Task<ServiceResult<TopicsResult>> GetTopicsByWorkflowAndParticipantAsync(string workflowId, string participantId, int page, int pageSize);
    Task<ServiceResult<int>> DeleteMessagesByActivationAsync(string tenantId, string agentName, string activationName);
    /// <summary>
    /// Marks all messages in the thread up to and including the given cutoff as read.
    /// The cutoff is either an explicit timestamp, or resolved from a messageId's CreatedAt.
    /// Exactly one of <paramref name="timestamp"/> or <paramref name="messageId"/> must be provided.
    /// <paramref name="scope"/> null marks every topic; an empty string marks only the default
    /// (null-scope) topic; any other value marks only that topic.
    /// MarkedCount counts what this call marked; UnreadCount stays thread-wide across every topic.
    /// Both include only Outgoing Chat and File messages.
    /// </summary>
    Task<ServiceResult<MarkThreadReadResult>> MarkThreadAsReadAsync(string threadId, DateTime? timestamp, string? messageId, string? scope = null);

    /// <summary>
    /// Unread Outgoing Chat and File messages in the thread for a workflow and participant:
    /// the thread-wide total and a per-topic breakdown listing only topics with unread messages.
    /// A missing thread yields zeros with a null ThreadId.
    /// </summary>
    Task<ServiceResult<ThreadUnreadResult>> GetUnreadCountsAsync(string workflowId, string participantId);
}

/// <summary>
/// Result of marking a thread's messages as read.
/// Both counts include only Outgoing Chat and File messages.
/// </summary>
public class MarkThreadReadResult
{
    public long MarkedCount { get; set; }
    public long UnreadCount { get; set; }
}

/// <summary>
/// Unread Outgoing Chat and File messages in one thread, thread-wide and per topic.
/// </summary>
public class ThreadUnreadResult
{
    /// <summary>Null when no thread exists yet for the workflow and participant.</summary>
    public string? ThreadId { get; set; }
    public long UnreadMessages { get; set; }
    public int UnreadTopics { get; set; }
    /// <summary>Only topics with a non-zero count. A null Scope is the default topic.</summary>
    public required List<UnreadTopicCount> Topics { get; set; }
}

public class MessageService : IMessageService
{
    private readonly ILogger<MessageService> _logger;
    private readonly ITenantContext _tenantContext;

    private readonly IConversationRepository _conversationRepository;
    private readonly IWorkflowSignalService _workflowSignalService;
    private readonly IFeedbackService _feedbackService;
    private readonly IMessageFileStorage _fileStorage;
    private readonly IActivationValidationService _activationValidationService;
    private readonly IIncomingOriginCache _incomingOriginCache;
    private readonly bool _validateActivation;
    private readonly TimeSpan _heartbeatRetention;
    private readonly TimeSpan _messageRetention;
    private readonly TimeSpan _healthCheckRetention;
    private readonly TimeSpan _toolCallRetention;
    private readonly int _toolCallMaxBytes;

    public MessageService(
        ILogger<MessageService> logger,
        ITenantContext tenantContext,
        IConversationRepository conversationRepository,
        IWorkflowSignalService workflowSignalService,
        IFeedbackService feedbackService,
        IMessageFileStorage fileStorage,
        IActivationValidationService activationValidationService,
        IConfiguration configuration,
        IIncomingOriginCache incomingOriginCache)
    {
        _logger = logger;
        _tenantContext = tenantContext;
        _conversationRepository = conversationRepository;
        _workflowSignalService = workflowSignalService;
        _feedbackService = feedbackService;
        _fileStorage = fileStorage;
        _activationValidationService = activationValidationService ?? throw new ArgumentNullException(nameof(activationValidationService));
        _incomingOriginCache = incomingOriginCache ?? throw new ArgumentNullException(nameof(incomingOriginCache));
        _validateActivation = configuration.GetValue("Messaging:ValidateActivation", defaultValue: true);
        _heartbeatRetention = ConfigDuration.Get(configuration, "Messaging:HeartbeatRetention", logger) ?? TimeSpan.FromHours(1);
        _messageRetention = ConfigDuration.Get(configuration, "Messaging:MessageRetention", logger) ?? TimeSpan.FromDays(180);
        _healthCheckRetention = ConfigDuration.Get(configuration, "Messaging:HealthCheckRetention", logger) ?? TimeSpan.FromDays(1);
        _toolCallRetention = ConfigDuration.Get(configuration, "Messaging:ToolCallRetention", logger) ?? _messageRetention;
        _toolCallMaxBytes = configuration.GetValue("Messaging:ToolCallMaxBytes", defaultValue: 65536);
    }

    /// <summary>
    /// Scheduled health-check chats run every few minutes, so they are kept briefly
    /// (default 1 day) instead of for the normal message retention.
    /// Replies are matched by participant because agents may set their own origin.
    /// </summary>
    private TimeSpan GetRetention(ChatOrDataRequest request, bool isHeartbeat)
    {
        if (isHeartbeat)
            return _heartbeatRetention;

        var isHealthCheck = request.ParticipantId == HealthChecks.ChatHealthCheckExecutor.ParticipantId
            || (request.Origin?.StartsWith("health-check", StringComparison.OrdinalIgnoreCase) ?? false);
        return isHealthCheck ? _healthCheckRetention : _messageRetention;
    }

    public async Task<ServiceResult<string>> ProcessHandoff(HandoffRequest request)
    {
        _logger.LogInformation("Processing handover for thread {ThreadId}", LogSanitizer.Sanitize(request.ThreadId));

        try
        {
            if (request.ThreadId == null)
            {
                throw new ArgumentNullException(nameof(request.ThreadId), "ThreadId is required to handover a conversation");
            }

            // Add the tenantId to the workflowId
            if (!request.TargetWorkflowId.StartsWith(_tenantContext.TenantId + ":"))
            {
                request.TargetWorkflowId = $"{_tenantContext.TenantId}:{request.TargetWorkflowId}";
            }

            // Instead of updating the existing thread's workflow type (which might violate unique constraints),
            // we should create or get a thread for the target workflow type
            var targetThread = new ConversationThread
            {
                TenantId = _tenantContext.TenantId,
                WorkflowId = request.TargetWorkflowId,
                WorkflowType = request.TargetWorkflowType,
                Agent = request.SourceAgent,
                ParticipantId = request.ParticipantId,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                CreatedBy = _tenantContext.LoggedInUser,
                Status = ConversationThreadStatus.Active
            };

            // This will either create a new thread or return the existing one
            var targetThreadId = await _conversationRepository.CreateOrGetThreadIdAsync(targetThread);

            var messageRequest = new ChatOrDataRequest
            {
                ParticipantId = request.ParticipantId,
                WorkflowId = request.TargetWorkflowId,
                WorkflowType = request.TargetWorkflowType,
                Text = $"{request.SourceWorkflowType} -> {request.TargetWorkflowType}",
                Data = request.Data,
                Authorization = request.Authorization
            };

            await SaveMessage(targetThreadId, messageRequest, MessageDirection.Outgoing, MessageType.Handoff);

            messageRequest.Text = request.Text;

            var inboundResult = await ProcessIncomingMessage(new ChatOrDataRequest
            {
                ParticipantId = request.ParticipantId,
                WorkflowId = request.TargetWorkflowId,
                WorkflowType = request.TargetWorkflowType,
                Text = request.Text,
                Data = request.Data,
                Scope = request.Scope,
                Authorization = request.Authorization
            }, MessageType.Chat);

            if (!inboundResult.IsSuccess)
            {
                _logger.LogWarning(
                    "Handoff inbound message rejected for target workflow {WorkflowId}: {Error}",
                    LogSanitizer.Sanitize(request.TargetWorkflowId), LogSanitizer.Sanitize(inboundResult.ErrorMessage));
                return ServiceResult<string>.Failure(
                    inboundResult.ErrorMessage ?? "Failed to process handoff inbound message",
                    inboundResult.StatusCode);
            }

            return ServiceResult<string>.Success(targetThreadId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing handover");
            throw;
        }
    }

    public async Task<ServiceResult<List<ConversationMessageDto>>> GetThreadHistoryAsync(string threadId, int page, int pageSize, string? scope, IReadOnlyCollection<MessageType>? includeTypes = null)
    {
        if (page < 1 || pageSize < 1)
        {
            _logger.LogWarning("Invalid request: page {Page} and pageSize {PageSize} must be greater than 0", page, pageSize);
            return ServiceResult<List<ConversationMessageDto>>.BadRequest("Page and PageSize must be greater than 0");
        }
        var messages = await _conversationRepository.GetMessagesByThreadIdAsync(_tenantContext.TenantId, threadId, page, pageSize, scope, includeTypes);
        var withFeedback = await _feedbackService.BuildMessagesWithFeedbackAsync(messages, _tenantContext.TenantId);
        return ServiceResult<List<ConversationMessageDto>>.Success(withFeedback);
    }

    public async Task<ServiceResult<List<ConversationMessageDto>>> GetThreadHistoryAsync(string workflowId, string participantId, int page, int pageSize, string? scope, IReadOnlyCollection<MessageType>? includeTypes = null, string sortOrder = "desc")
    {
        try
        {
            _logger.LogInformation("Getting message history for workflowId {WorkflowId}, participant {ParticipantId}, page {Page}, pageSize {PageSize}, sortOrder {SortOrder}",
                workflowId, participantId, page, pageSize, sortOrder);

            if (string.IsNullOrEmpty(workflowId) || string.IsNullOrEmpty(participantId))
            {
                _logger.LogWarning("Invalid request: missing required fields workflowId {WorkflowId}, participant {ParticipantId}", LogSanitizer.Sanitize(workflowId), LogSanitizer.Sanitize(participantId));
                return ServiceResult<List<ConversationMessageDto>>.BadRequest("WorkflowId and ParticipantId are required");
            }

            if (page < 1 || pageSize < 1)
            {
                _logger.LogWarning("Invalid request: page {Page} and pageSize {PageSize} must be greater than 0", page, pageSize);
                return ServiceResult<List<ConversationMessageDto>>.BadRequest("Page and PageSize must be greater than 0");
            }

            // Get messages directly by workflow and participant IDs
            var messages = await _conversationRepository.GetMessagesByWorkflowAndParticipantAsync(workflowId, participantId, page, pageSize, scope, sortOrder, includeTypes);

            _logger.LogInformation("Found {Count} messages for workflowId {WorkflowId}, participant {ParticipantId}", messages.Count, LogSanitizer.Sanitize(workflowId), LogSanitizer.Sanitize(participantId));

            var withFeedback = await _feedbackService.BuildMessagesWithFeedbackAsync(messages, _tenantContext.TenantId);
            return ServiceResult<List<ConversationMessageDto>>.Success(withFeedback);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting message history for workflowId {WorkflowId}, participant {ParticipantId}", LogSanitizer.Sanitize(workflowId), LogSanitizer.Sanitize(participantId));
            throw;
        }
    }

    public async Task<ServiceResult<string>> ProcessOutgoingMessage(ChatOrDataRequest request, MessageType messageType)
    {
        _logger.LogInformation("Processing outbound message from workflow {WorkflowId} to participant {ParticipantId}",
             LogSanitizer.Sanitize(request.WorkflowId), LogSanitizer.Sanitize(request.ParticipantId));

        var totalStopwatch = Stopwatch.StartNew();
        long threadMs = 0;
        long originMs = 0;
        long saveMs = 0;

        try
        {
            // Generate RequestId if not provided for request tracking and correlation
            if (string.IsNullOrEmpty(request.RequestId))
            {
                request.RequestId = MessageRequestProcessor.GenerateRequestId(
                    request.WorkflowId ?? $"{_tenantContext.TenantId}:{request.WorkflowType}", 
                    request.ParticipantId);
            }

            var segment = Stopwatch.StartNew();
            var threadId = await CreateOrGetThread(request);
            threadMs = segment.ElapsedMilliseconds;

            // Normalize scope for topic-scoped lookups (prevents replies from being routed to wrong channel)
            var replyScope = string.IsNullOrWhiteSpace(request.Scope) ? null : request.Scope.Trim();

            // Auto-populate origin and platform metadata from last incoming message in the SAME topic if not provided.
            // Scope filtering ensures web replies don't get routed to Slack/Teams when the last message in thread was from another topic.
            // Prefer the in-memory cache populated on inbound save; fall back to a single MongoDB query.
            // File messages must never inherit last-incoming Data (that may be Slack metadata or another user's file refs).
            if (messageType == MessageType.File)
            {
                if (string.IsNullOrEmpty(request.Origin))
                {
                    segment.Restart();
                    var (lastOrigin, _) = await GetLastIncomingOriginAndDataCachedAsync(threadId, replyScope);
                    originMs = segment.ElapsedMilliseconds;

                    if (!string.IsNullOrEmpty(lastOrigin))
                    {
                        request.Origin = lastOrigin;
                        _logger.LogInformation("Auto-populated origin from last incoming message in scope {Scope}: {Origin}", LogSanitizer.Sanitize(replyScope ?? "default"), LogSanitizer.Sanitize(lastOrigin));
                    }
                }
            }
            else if (string.IsNullOrEmpty(request.Origin) || request.Data == null)
            {
                segment.Restart();
                var (lastOrigin, lastData) = await GetLastIncomingOriginAndDataCachedAsync(threadId, replyScope);
                originMs = segment.ElapsedMilliseconds;

                if (string.IsNullOrEmpty(request.Origin) && !string.IsNullOrEmpty(lastOrigin))
                {
                    request.Origin = lastOrigin;
                    _logger.LogInformation("Auto-populated origin from last incoming message in scope {Scope}: {Origin}", LogSanitizer.Sanitize(replyScope ?? "default"), LogSanitizer.Sanitize(lastOrigin));
                }

                // Auto-populate platform-specific metadata (e.g., Slack channel, Teams conversation) if not provided
                if (request.Data == null && !string.IsNullOrEmpty(request.Origin) && request.Origin.StartsWith("app:") && lastData != null)
                {
                    request.Data = lastData;
                    _logger.LogInformation("Auto-populated platform metadata from last incoming message in scope {Scope}", LogSanitizer.Sanitize(replyScope ?? "default"));
                }
            }

            segment.Restart();
            var message = await SaveMessage(threadId, request, MessageDirection.Outgoing, messageType);
            saveMs = segment.ElapsedMilliseconds;

            _logger.LogInformation(
                "Outbound message timing: total={TotalMs}ms thread={ThreadMs}ms originLookup={OriginMs}ms save={SaveMs}ms threadId={ThreadId}",
                totalStopwatch.ElapsedMilliseconds, threadMs, originMs, saveMs, LogSanitizer.Sanitize(threadId));

            return ServiceResult<string>.Success(message.ThreadId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing outbound message");
            throw;
        }
    }

    public async Task<ServiceResult<string>> ProcessToolCallAsync(ToolCallRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.CallId) || string.IsNullOrWhiteSpace(request.ToolName))
        {
            return ServiceResult<string>.BadRequest("callId and toolName are required");
        }

        if (string.IsNullOrEmpty(request.ParticipantId))
        {
            return ServiceResult<string>.BadRequest("participantId is required");
        }

        if (string.IsNullOrEmpty(request.WorkflowId) && string.IsNullOrEmpty(request.WorkflowType))
        {
            return ServiceResult<string>.BadRequest("WorkflowId or WorkflowType is required");
        }

        // The agent trims; the server never truncates a record.
        var payloadBytes = RawJsonBytes(request.Arguments) + RawJsonBytes(request.Result);
        if (payloadBytes > _toolCallMaxBytes)
        {
            _logger.LogWarning("Rejected tool-call record {CallId} for tool {ToolName}: {Bytes} bytes exceeds {MaxBytes}",
                LogSanitizer.Sanitize(request.CallId), LogSanitizer.Sanitize(request.ToolName), payloadBytes, _toolCallMaxBytes);
            return ServiceResult<string>.Failure(
                $"Tool-call record exceeds {_toolCallMaxBytes} bytes", StatusCode.PayloadTooLarge);
        }

        var threadRequest = new ChatOrDataRequest
        {
            ParticipantId = request.ParticipantId,
            WorkflowId = request.WorkflowId,
            WorkflowType = request.WorkflowType
        };
        var threadId = await CreateOrGetThread(threadRequest);

        var now = DateTime.UtcNow;
        var message = new ConversationMessage
        {
            ThreadId = threadId,
            TenantId = _tenantContext.TenantId,
            ParticipantId = request.ParticipantId,
            Scope = string.IsNullOrWhiteSpace(request.Scope) ? null : request.Scope.Trim(),
            CreatedAt = now,
            UpdatedAt = now,
            CreatedBy = _tenantContext.LoggedInUser,
            Direction = MessageDirection.Outgoing,
            Status = MessageStatus.Read,
            WorkflowId = threadRequest.WorkflowId ?? $"{_tenantContext.TenantId}:{threadRequest.WorkflowType}",
            WorkflowType = threadRequest.WorkflowType!,
            MessageType = MessageType.ToolCall,
            ToolCallId = request.CallId,
            Data = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["callId"] = request.CallId,
                ["toolName"] = request.ToolName,
                ["arguments"] = request.Arguments,
                ["result"] = request.Result
            }),
            ExpiresAt = now.Add(_toolCallRetention)
        };

        var messageId = await _conversationRepository.UpsertToolCallAsync(message);

        // Only the ids and the tool name are logged, never the arguments or the result.
        _logger.LogInformation("Stored tool-call record {CallId} for tool {ToolName} as message {MessageId} in thread {ThreadId}",
            LogSanitizer.Sanitize(request.CallId), LogSanitizer.Sanitize(request.ToolName),
            LogSanitizer.Sanitize(messageId), LogSanitizer.Sanitize(threadId));

        return ServiceResult<string>.Success(threadId);
    }

    private static int RawJsonBytes(JsonElement? element) =>
        element is { } value ? Encoding.UTF8.GetByteCount(value.GetRawText()) : 0;

    public async Task<ServiceResult<string>> ProcessIncomingMessage(ChatOrDataRequest request, MessageType messageType)
    {
        if (request.WorkflowId == null && request.WorkflowType == null)
        {
            throw new Exception("WorkflowId or WorkflowType is required");
        }

        if (request.WorkflowId == null && request.WorkflowType != null)
        {
            ExtractWorkflowId(request);
        }

        if (request.Authorization == null && _tenantContext.Authorization != null)
        {
            request.Authorization = _tenantContext.Authorization;
        }

        // Generate RequestId if not provided for request tracking and correlation
        if (string.IsNullOrEmpty(request.RequestId))
        {
            request.RequestId = MessageRequestProcessor.GenerateRequestId(
                request.WorkflowId!, 
                request.ParticipantId);
        }

        // WorkflowId cant start or end with ':'
        if (request.WorkflowId!.StartsWith(':') || request.WorkflowId!.EndsWith(':'))
        {
            throw new Exception("WorkflowId cant start or end with ':'");
        }

        //check if workflowId contains colons but doesn't start with tenantId
        if (request.WorkflowId!.Contains(':') && !request.WorkflowId.StartsWith(_tenantContext.TenantId + ":"))
        {
            throw new Exception("WorkflowId must start with tenantId. WorkflowId: " + request.WorkflowId);
        }
        //if workflowId doesn't contain colons, add tenantId to the beginning
        if (!string.IsNullOrEmpty(request.WorkflowId) && !request.WorkflowId!.Contains(':'))
        {
            request.WorkflowId = $"{_tenantContext.TenantId}:{request.WorkflowType}:{request.WorkflowId}";
        }

        _logger.LogInformation("Processing inbound message for WorkflowId `{WorkflowId}` from participant {ParticipantId}",
            LogSanitizer.Sanitize(request.WorkflowId), LogSanitizer.Sanitize(request.ParticipantId));

        var totalStopwatch = Stopwatch.StartNew();
        long validationMs = 0;
        long threadMs = 0;
        long saveMs = 0;
        long signalMs = 0;

        // Reject messages targeting unregistered agents / inactive activations before writing
        // a thread or starting a Temporal workflow via SignalWithStart.
        if (_validateActivation)
        {
            var segment = Stopwatch.StartNew();
            var validation = await _activationValidationService.ValidateWorkflowTargetAsync(
                _tenantContext.TenantId, request.ActivationWorkflowId ?? request.WorkflowId!, request.WorkflowType!);
            validationMs = segment.ElapsedMilliseconds;
            if (!validation.IsSuccess)
            {
                _logger.LogWarning(
                    "Inbound message rejected for WorkflowId `{WorkflowId}` from participant {ParticipantId}: {Error}",
                    LogSanitizer.Sanitize(request.WorkflowId),
                    LogSanitizer.Sanitize(request.ParticipantId),
                    LogSanitizer.Sanitize(validation.ErrorMessage));
                return ServiceResult<string>.Failure(
                    validation.ErrorMessage ?? "Activation validation failed",
                    validation.StatusCode);
            }
        }
        
        // Critical Operation: If the threadId is not provided, we need to create a new thread
        var threadSegment = Stopwatch.StartNew();
        var threadId = await CreateOrGetThread(request);
        threadMs = threadSegment.ElapsedMilliseconds;

        // Save and signal in parallel: the Temporal payload already carries the message text,
        // so SignalWithStart does not depend on the Mongo insert completing first.
        var saveTask = TimedAsync(
            () => SaveMessage(threadId, request, MessageDirection.Incoming, messageType),
            ms => saveMs = ms);
        var signalTask = TimedAsync(
            () => SignalWorkflowAsync(threadId, request, messageType),
            ms => signalMs = ms);
        await Task.WhenAll(saveTask, signalTask);

        CacheIncomingOriginAndData(threadId, request);

        _logger.LogInformation(
            "Inbound message timing: total={TotalMs}ms validation={ValidationMs}ms thread={ThreadMs}ms save={SaveMs}ms signal={SignalMs}ms workflowId={WorkflowId}",
            totalStopwatch.ElapsedMilliseconds,
            validationMs,
            threadMs,
            saveMs,
            signalMs,
            LogSanitizer.Sanitize(request.WorkflowId));
        _logger.LogInformation("Successfully processed inbound message");

        return ServiceResult<string>.Success(threadId);
    }

    private void ExtractWorkflowId(ChatOrDataRequest request)
    {
        if (!string.IsNullOrEmpty(request.WorkflowId))
        {
            return;
        }

        if (request.WorkflowType == null)
        {
            throw new Exception("WorkflowType is required when WorkflowId is not provided");
        }
        request.WorkflowId = $"{_tenantContext.TenantId}:{request.WorkflowType}";
    }

    private static async Task TimedAsync(Func<Task> action, Action<long> setElapsedMs)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            await action();
        }
        finally
        {
            setElapsedMs(stopwatch.ElapsedMilliseconds);
        }
    }

    private static async Task<T> TimedAsync<T>(Func<Task<T>> action, Action<long> setElapsedMs)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            return await action();
        }
        finally
        {
            setElapsedMs(stopwatch.ElapsedMilliseconds);
        }
    }

    private void CacheIncomingOriginAndData(string threadId, ChatOrDataRequest request)
    {
        _incomingOriginCache.Set(
            _tenantContext.TenantId,
            threadId,
            request.Scope,
            new IncomingOriginData(request.Origin, request.Data));
    }

    private async Task<(string? Origin, object? Data)> GetLastIncomingOriginAndDataCachedAsync(string threadId, string? scope)
    {
        var cached = _incomingOriginCache.Get(_tenantContext.TenantId, threadId, scope);
        if (cached != null)
        {
            return (cached.Origin, cached.Data);
        }

        var (origin, data) = await _conversationRepository.GetLastIncomingOriginAndDataAsync(
            threadId, _tenantContext.TenantId, scope);

        _incomingOriginCache.Set(_tenantContext.TenantId, threadId, scope, new IncomingOriginData(origin, data));

        return (origin, data);
    }

    private async Task SignalWorkflowAsync(string threadId,ChatOrDataRequest request, MessageType messageType)
    {
        if (request.WorkflowType == null)
        {
            throw new Exception("WorkflowType is required");
        }

        var agent = request.WorkflowType.Split(":").FirstOrDefault()?.Trim() ?? throw new Exception("WorkflowType should be in the format of <agent>:<workflowType>");
        var signalRequest = new WorkflowSignalWithStartRequest
        {
            SignalName = Constants.SIGNAL_INBOUND_CHAT_OR_DATA,
            TargetWorkflowId = request.WorkflowId,
            TargetWorkflowType = request.WorkflowType,            
            SourceAgent = agent,
            ParticipantId = request.ParticipantId,
            Payload = new {
                 Agent = agent,
                 ThreadId = threadId,
                 request.ParticipantId,
                 // The user who actually sent this message, from the X-On-Behalf-Of header. Agents
                 // attribute the logs this message triggers to it; null when no header was sent.
                 InitiatedBy = _tenantContext.OnBehalfOf,
                 request.Text, 
                 request.RequestId,
                 request.Scope,
                 request.Hint,
                 request.TaskId,
                 request.Data,
                 Type = messageType.ToString(),
                 request.Authorization,
                 request.Metadata
            }
        };
        await _workflowSignalService.SignalWithStartWorkflow(signalRequest);
    }

    private async Task<string> CreateOrGetThread(ChatOrDataRequest request)
    {
        if (request.WorkflowType == null)
        {
            throw new Exception("WorkflowType is required");
        }

        var agent = request.WorkflowType.Split(":").FirstOrDefault()?.Trim() ?? throw new Exception("WorkflowType should be in the format of <agent>:<workflowType>");
        var thread = new ConversationThread
        {
            TenantId = _tenantContext.TenantId,
            WorkflowId = request.WorkflowId ?? $"{_tenantContext.TenantId}:{request.WorkflowType}",
            WorkflowType = request.WorkflowType,
            Agent = agent,
            ParticipantId = request.ParticipantId,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            CreatedBy = _tenantContext.LoggedInUser,
            Status = ConversationThreadStatus.Active
        };

        var threadId = await _conversationRepository.CreateOrGetThreadIdAsync(thread);
        return threadId;
    }
    
    private async Task<ConversationMessage> SaveMessage(string threadId,ChatOrDataRequest request, MessageDirection direction, MessageType messageType)
    {
        // Normalize empty scope to null (empty string and null both represent the default topic)
        var normalizedScope = string.IsNullOrWhiteSpace(request.Scope) ? null : request.Scope.Trim();

        var now = DateTime.UtcNow;
        // Heartbeat messages (incoming or outgoing) get a short TTL (default 1h) to avoid database bloat
        var isHeartbeat = messageType == MessageType.Heartbeat ||
            string.Equals(request.Origin, "heartbeat", StringComparison.OrdinalIgnoreCase);
        var expiresAt = now.Add(GetRetention(request, isHeartbeat));

        var message = new ConversationMessage
        {
            ThreadId = threadId,
            ParticipantId = request.ParticipantId,
            TenantId = _tenantContext.TenantId,
            Hint = request.Hint,
            TaskId = request.TaskId,
            Scope = normalizedScope,  // Use normalized scope
            RequestId = request.RequestId,
            CreatedAt = now,
            UpdatedAt = now,
            CreatedBy = _tenantContext.LoggedInUser,
            Direction = direction,
            Text = request.Text,
            Status = ConversationMessageReadRules.InitialStatus(direction, messageType),
            Data = request.Data, // Assign original metadata
            WorkflowId = request.WorkflowId ?? $"{_tenantContext.TenantId}:{request.WorkflowType}",
            WorkflowType = request.WorkflowType ?? throw new Exception("WorkflowType is required"),
            MessageType = messageType,
            Origin = request.Origin,
            ExpiresAt = expiresAt
        };

        // Save the message with transaction support
        message.Id = await _conversationRepository.SaveMessageAsync(message);
        _logger.LogInformation("Created conversation message {MessageId} in thread {ThreadId}", LogSanitizer.Sanitize(message.Id), LogSanitizer.Sanitize(message.ThreadId));

        return message;
    }

    public async Task<ServiceResult<bool>> DeleteThreadAsync(string workflowId, string participantId)
    {
        try
        {
            _logger.LogInformation("Attempting to delete thread for workflowId {WorkflowId}, participant {ParticipantId}", 
                LogSanitizer.Sanitize(workflowId), LogSanitizer.Sanitize(participantId));

            if (string.IsNullOrEmpty(workflowId) || string.IsNullOrEmpty(participantId))
            {
                _logger.LogWarning("Invalid request: missing required fields workflowId {WorkflowId}, participant {ParticipantId}", 
                    LogSanitizer.Sanitize(workflowId), LogSanitizer.Sanitize(participantId));
                return ServiceResult<bool>.BadRequest("WorkflowId and ParticipantId are required");
            }

            // First, find the thread ID using workflowId and participantId
            var threadId = await _conversationRepository.TryGetThreadIdAsync(_tenantContext.TenantId, workflowId, participantId);
            if (threadId == null)
            {
                _logger.LogWarning("Thread not found for workflowId {WorkflowId}, participant {ParticipantId}, tenant {TenantId}",
                    LogSanitizer.Sanitize(workflowId), LogSanitizer.Sanitize(participantId), LogSanitizer.Sanitize(_tenantContext.TenantId));
                return ServiceResult<bool>.NotFound("Thread not found");
            }

            // Delete all messages in the thread first
            await _conversationRepository.DeleteMessagesByThreadIdAsync(threadId);
            _logger.LogInformation("Deleted messages for thread {ThreadId}", LogSanitizer.Sanitize(threadId));

            // Delete the thread
            var result = await _conversationRepository.DeleteThreadAsync(threadId, _tenantContext.TenantId);
            
            if (!result)
            {
                _logger.LogWarning("Failed to delete thread {ThreadId} for workflowId {WorkflowId}, participant {ParticipantId}", 
                    LogSanitizer.Sanitize(threadId), LogSanitizer.Sanitize(workflowId), LogSanitizer.Sanitize(participantId));
                return ServiceResult<bool>.InternalServerError("Failed to delete thread");
            }

            _logger.LogInformation("Successfully deleted thread {ThreadId} for workflowId {WorkflowId}, participant {ParticipantId}", 
                LogSanitizer.Sanitize(threadId), LogSanitizer.Sanitize(workflowId), LogSanitizer.Sanitize(participantId));
            return ServiceResult<bool>.Success(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deleting thread for workflowId {WorkflowId}, participant {ParticipantId}",
                LogSanitizer.Sanitize(workflowId), LogSanitizer.Sanitize(participantId));
            return ServiceResult<bool>.InternalServerError("An error occurred while deleting the thread");
        }
    }

    public async Task<ServiceResult<int>> DeleteMessagesByActivationAsync(string tenantId, string agentName, string activationName)
    {
        if (string.IsNullOrEmpty(tenantId) || string.IsNullOrEmpty(agentName) || string.IsNullOrEmpty(activationName))
        {
            return ServiceResult<int>.BadRequest("TenantId, AgentName, and ActivationName are required");
        }

        return await DeleteMessagesAsync(() => _conversationRepository.GetByTenantAgentAndActivationAsync(tenantId, agentName, activationName));
    }

    private async Task<ServiceResult<int>> DeleteMessagesAsync(Func<Task<List<ConversationThread>>> fetchCandidates)
    {
        try
        {
            var threads = await fetchCandidates();
            var deletedCount = 0;
            foreach (var thread in threads)
            {
                var deleted = await _conversationRepository.DeleteThreadAsync(thread.Id, thread.TenantId);
                if (deleted)
                {
                    deletedCount++;
                }
                else
                {
                    _logger.LogWarning(
                        "Failed to delete thread {ThreadId} for agent {AgentName}",
                        LogSanitizer.Sanitize(thread.Id), LogSanitizer.Sanitize(thread.Agent));
                }
            }

            _logger.LogInformation(
                "Deleted {DeletedCount} of {TotalCount} thread(s)",
                deletedCount, threads.Count);

            return ServiceResult<int>.Success(deletedCount);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deleting threads.");
            return ServiceResult<int>.InternalServerError("An error occurred while deleting threads");
        }
    }

    public async Task<ServiceResult<bool>> DeleteMessagesByTopicAsync(string workflowId, string participantId, string? topic)
    {
        try
        {
            _logger.LogInformation("Attempting to delete messages for workflowId {WorkflowId}, participant {ParticipantId}, topic {Topic}", 
                LogSanitizer.Sanitize(workflowId), LogSanitizer.Sanitize(participantId), LogSanitizer.Sanitize(topic ?? "null"));

            if (string.IsNullOrEmpty(workflowId) || string.IsNullOrEmpty(participantId))
            {
                _logger.LogWarning("Invalid request: missing required fields workflowId {WorkflowId}, participant {ParticipantId}", 
                    LogSanitizer.Sanitize(workflowId), LogSanitizer.Sanitize(participantId));
                return ServiceResult<bool>.BadRequest("WorkflowId and ParticipantId are required");
            }

            // Collect referenced GridFS file ids before deleting the messages so we can
            // clean up the stored blobs afterwards (references are gone once messages are deleted).
            var fileIds = await _conversationRepository.GetFileIdsByWorkflowParticipantAndScopeAsync(
                _tenantContext.TenantId, workflowId, participantId, topic);

            // Delete messages by workflow, participant, and scope (topic)
            var result = await _conversationRepository.DeleteMessagesByWorkflowParticipantAndScopeAsync(
                _tenantContext.TenantId, workflowId, participantId, topic);

            if (!result)
            {
                _logger.LogWarning("Failed to delete messages for workflowId {WorkflowId}, participant {ParticipantId}, topic {Topic}", 
                    LogSanitizer.Sanitize(workflowId), LogSanitizer.Sanitize(participantId), LogSanitizer.Sanitize(topic ?? "null"));
                return ServiceResult<bool>.InternalServerError("Failed to delete messages");
            }

            // Best-effort cleanup of stored file blobs. Failure here must not fail the delete.
            if (fileIds.Count > 0)
            {
                try
                {
                    await _fileStorage.DeleteAsync(_tenantContext.TenantId, fileIds);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to clean up {Count} stored files after deleting messages for workflowId {WorkflowId}",
                        fileIds.Count, LogSanitizer.Sanitize(workflowId));
                }
            }

            _logger.LogInformation("Successfully deleted messages for workflowId {WorkflowId}, participant {ParticipantId}, topic {Topic}", 
                LogSanitizer.Sanitize(workflowId), LogSanitizer.Sanitize(participantId), LogSanitizer.Sanitize(topic ?? "null"));
            return ServiceResult<bool>.Success(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deleting messages for workflowId {WorkflowId}, participant {ParticipantId}, topic {Topic}", 
                LogSanitizer.Sanitize(workflowId), LogSanitizer.Sanitize(participantId), LogSanitizer.Sanitize(topic ?? "null"));
            return ServiceResult<bool>.InternalServerError("An error occurred while deleting messages");
        }
    }

    public async Task<ServiceResult<MarkThreadReadResult>> MarkThreadAsReadAsync(string threadId, DateTime? timestamp, string? messageId, string? scope = null)
    {
        try
        {
            if (string.IsNullOrEmpty(threadId))
            {
                return ServiceResult<MarkThreadReadResult>.BadRequest("ThreadId is required");
            }

            var hasTimestamp = timestamp.HasValue;
            var hasMessageId = !string.IsNullOrWhiteSpace(messageId);

            if (hasTimestamp == hasMessageId)
            {
                return ServiceResult<MarkThreadReadResult>.BadRequest(
                    "Provide exactly one of timestamp or messageId");
            }

            var tenantId = _tenantContext.TenantId;
            DateTime cutoff;

            if (hasMessageId)
            {
                var anchorMessage = await _conversationRepository.GetMessageByIdAsync(messageId!, tenantId);
                if (anchorMessage == null || anchorMessage.ThreadId != threadId)
                {
                    return ServiceResult<MarkThreadReadResult>.NotFound("Message not found in the specified thread");
                }
                cutoff = anchorMessage.CreatedAt;
            }
            else
            {
                cutoff = timestamp!.Value;
            }

            // Two separate queries, so the count is a snapshot taken after the update, not atomic with it.
            // Keep the count second: a message that lands between the calls is then included, not missed.
            var markedCount = await _conversationRepository.MarkThreadMessagesAsReadAsync(tenantId, threadId, cutoff, scope);
            var unreadCount = await _conversationRepository.GetUnreadMessageCountAsync(tenantId, threadId);

            _logger.LogInformation("Marked {MarkedCount} messages as read in thread {ThreadId} scope {Scope}; {UnreadCount} remain unread thread-wide",
                markedCount, LogSanitizer.Sanitize(threadId), LogSanitizer.Sanitize(scope ?? "<all>"), unreadCount);

            return ServiceResult<MarkThreadReadResult>.Success(new MarkThreadReadResult
            {
                MarkedCount = markedCount,
                UnreadCount = unreadCount
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error marking thread {ThreadId} as read", LogSanitizer.Sanitize(threadId));
            return ServiceResult<MarkThreadReadResult>.InternalServerError("An error occurred while marking the thread as read");
        }
    }

    public async Task<ServiceResult<ThreadUnreadResult>> GetUnreadCountsAsync(string workflowId, string participantId)
    {
        try
        {
            if (string.IsNullOrEmpty(workflowId) || string.IsNullOrEmpty(participantId))
            {
                return ServiceResult<ThreadUnreadResult>.BadRequest("WorkflowId and ParticipantId are required");
            }

            var tenantId = _tenantContext.TenantId;
            var threadId = await _conversationRepository.TryGetThreadIdAsync(tenantId, workflowId, participantId);
            if (threadId == null)
            {
                _logger.LogInformation("Thread not found for workflowId {WorkflowId}, participant {ParticipantId}; reporting no unread messages",
                    LogSanitizer.Sanitize(workflowId), LogSanitizer.Sanitize(participantId));
                return ServiceResult<ThreadUnreadResult>.Success(new ThreadUnreadResult
                {
                    ThreadId = null,
                    UnreadMessages = 0,
                    UnreadTopics = 0,
                    Topics = new List<UnreadTopicCount>()
                });
            }

            // One aggregation answers both numbers, so the total always equals the sum of the topics.
            var topics = await _conversationRepository.GetUnreadCountsByScopeAsync(tenantId, threadId);

            return ServiceResult<ThreadUnreadResult>.Success(new ThreadUnreadResult
            {
                ThreadId = threadId,
                UnreadMessages = topics.Sum(t => t.UnreadCount),
                UnreadTopics = topics.Count,
                Topics = topics
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting unread counts for workflowId {WorkflowId}, participant {ParticipantId}",
                LogSanitizer.Sanitize(workflowId), LogSanitizer.Sanitize(participantId));
            return ServiceResult<ThreadUnreadResult>.InternalServerError("An error occurred while retrieving unread counts");
        }
    }

    public async Task<ServiceResult<string?>> GetLastTaskIdAsync(string workflowId, string participantId, string? scope = null)
    {
        try
        {
            _logger.LogInformation("Getting last task id for workflowId {WorkflowId}, participant {ParticipantId}, scope {Scope}",
                LogSanitizer.Sanitize(workflowId), LogSanitizer.Sanitize(participantId), LogSanitizer.Sanitize(scope ?? "null"));

            if (string.IsNullOrEmpty(workflowId) || string.IsNullOrEmpty(participantId))
            {
                _logger.LogWarning("Invalid request: missing required fields workflowId {WorkflowId}, participant {ParticipantId}",
                    LogSanitizer.Sanitize(workflowId), LogSanitizer.Sanitize(participantId));
                return ServiceResult<string?>.BadRequest("WorkflowId and ParticipantId are required");
            }

            var taskId = await _conversationRepository.GetLastTaskIdAsync(_tenantContext.TenantId, workflowId, participantId, scope);

            if (taskId == null)
            {
                _logger.LogInformation("No task id found for workflowId {WorkflowId}, participant {ParticipantId}, scope {Scope}",
                    LogSanitizer.Sanitize(workflowId), LogSanitizer.Sanitize(participantId), LogSanitizer.Sanitize(scope ?? "null"));
            }
            else
            {
                _logger.LogInformation("Found task id for workflowId {WorkflowId}, participant {ParticipantId}, scope {Scope}",
                    LogSanitizer.Sanitize(workflowId), LogSanitizer.Sanitize(participantId), LogSanitizer.Sanitize(scope ?? "null"));
            }

            return ServiceResult<string?>.Success(taskId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting last task id for workflowId {WorkflowId}, participant {ParticipantId}",
                LogSanitizer.Sanitize(workflowId), LogSanitizer.Sanitize(participantId));
            return ServiceResult<string?>.InternalServerError("An error occurred while getting the last task id");
        }
    }

    public async Task<ServiceResult<TopicsResult>> GetTopicsByWorkflowAndParticipantAsync(string workflowId, string participantId, int page, int pageSize)
    {
        try
        {
            _logger.LogInformation("Getting topics for workflowId {WorkflowId}, participant {ParticipantId}, page {Page}, pageSize {PageSize}",
                workflowId, participantId, page, pageSize);

            if (string.IsNullOrEmpty(workflowId) || string.IsNullOrEmpty(participantId))
            {
                _logger.LogWarning("Invalid request: missing required fields workflowId {WorkflowId}, participant {ParticipantId}", 
                    LogSanitizer.Sanitize(workflowId), LogSanitizer.Sanitize(participantId));
                return ServiceResult<TopicsResult>.BadRequest("WorkflowId and ParticipantId are required");
            }

            if (page < 1 || pageSize < 1)
            {
                _logger.LogWarning("Invalid request: page {Page} and pageSize {PageSize} must be greater than 0", page, pageSize);
                return ServiceResult<TopicsResult>.BadRequest("Page and PageSize must be greater than 0");
            }

            // Get the thread ID using workflowId and participantId
            var threadId = await _conversationRepository.TryGetThreadIdAsync(_tenantContext.TenantId, workflowId, participantId);
            if (threadId == null)
            {
                _logger.LogInformation("Thread not found for workflowId {WorkflowId}, participant {ParticipantId}, tenant {TenantId}. Returning empty topics list.", 
                    LogSanitizer.Sanitize(workflowId), LogSanitizer.Sanitize(participantId), LogSanitizer.Sanitize(_tenantContext.TenantId));
                
                // Return empty result when thread doesn't exist
                return ServiceResult<TopicsResult>.Success(new TopicsResult
                {
                    Topics = new List<TopicInfo>
                    {
                        new TopicInfo
                        {
                            Scope = null,
                            MessageCount = 0
                        }
                    },
                    Pagination = new PaginationMetadata
                    {
                        CurrentPage = page,
                        PageSize = pageSize,
                        TotalTopics = 1,
                        TotalPages = 1,
                        HasMore = false
                    }
                });
            }

            // Get topics for the thread
            var topicsResult = await _conversationRepository.GetTopicsByThreadIdAsync(_tenantContext.TenantId, threadId, page, pageSize);

            _logger.LogInformation("Found {Count} topics for workflowId {WorkflowId}, participant {ParticipantId}", 
                topicsResult.Topics.Count, LogSanitizer.Sanitize(workflowId), LogSanitizer.Sanitize(participantId));

            return ServiceResult<TopicsResult>.Success(topicsResult);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting topics for workflowId {WorkflowId}, participant {ParticipantId}", 
                LogSanitizer.Sanitize(workflowId), LogSanitizer.Sanitize(participantId));
            return ServiceResult<TopicsResult>.InternalServerError("An error occurred while retrieving topics");
        }
    }

}