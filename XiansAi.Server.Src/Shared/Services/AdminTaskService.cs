using System.Text.Json;
using Shared.Utils;
using Shared.Exceptions;
using Temporalio.Api.Enums.V1;
using Temporalio.Client;
using Temporalio.Exceptions;
using Shared.Utils.Services;
using Shared.Utils.Temporal;

namespace Shared.Services;

/// <summary>
/// Response model for task information in admin context.
/// </summary>
public class AdminTaskInfoResponse
{
    public required string WorkflowId { get; set; }
    public required string RunId { get; set; }
    public required string Title { get; set; }
    public required string Description { get; set; }
    public string DescriptionType { get; set; } = Constants.DefaultTaskDescriptionType;
    public required string WorkflowStatus { get; set; }
    public bool TimedOut { get; set; }
    public string? InitialWork { get; set; }
    public string? FinalWork { get; set; }
    public string? ParticipantId { get; set; }
    public required string Status { get; set; }
    public bool IsCompleted { get; set; }
    public string[]? AvailableActions { get; set; }
    public string? PerformedAction { get; set; }
    public string? Comment { get; set; }
    public DateTime? StartTime { get; set; }
    public DateTime? CloseTime { get; set; }
    public Dictionary<string, object>? Metadata { get; set; }

    /// <summary>
    /// True when the task is running but no worker answered, so it was rebuilt from history.
    /// Show it read-only: drafts and actions cannot be delivered until a worker is back.
    /// </summary>
    public bool WorkerUnavailable { get; set; }
    
    // Admin-specific fields
    public string? AgentName { get; set; }
    public string? ActivationName { get; set; }
    public string? TenantId { get; set; }
}

/// <summary>
/// Response model for paginated admin tasks list.
/// </summary>
public class AdminPaginatedTasksResponse
{
    public required List<AdminTaskInfoResponse> Tasks { get; set; }
    public string? NextPageToken { get; set; }
    public required int PageSize { get; set; }
    public required bool HasNextPage { get; set; }
    public int? TotalCount { get; set; }
}

/// <summary>
/// Response model for task statistics.
/// </summary>
public class TaskStatisticsResponse
{
    public required int Pending { get; set; }
    public required int Completed { get; set; }
    public required int TimedOut { get; set; }
    public required int Cancelled { get; set; }
    public required int Total { get; set; }
}

public interface IAdminTaskService
{
    Task<ServiceResult<AdminTaskInfoResponse>> GetTaskById(string workflowId);
    Task<ServiceResult<AdminPaginatedTasksResponse>> GetTasks(
        string tenantId,
        int? pageSize,
        string? pageToken,
        string? agentName,
        string? activationName,
        string? participantId,
        string? status);
    Task<ServiceResult<TaskStatisticsResponse>> GetTaskStatistics(
        string tenantId,
        DateTime? startDate,
        DateTime? endDate,
        string? participantId);
    Task<ServiceResult<Dictionary<(string AgentName, string ActivationName), int>>> GetTaskCountsByActivation(
        string tenantId,
        DateTime startDate,
        DateTime endDateExclusive);
    Task<ServiceResult<object>> UpdateDraft(string workflowId, string updatedDraft);
    Task<ServiceResult<object>> UpdateMetadata(string workflowId, Dictionary<string, object> metadata);
    Task<ServiceResult<object>> PerformAction(string workflowId, string action, string? comment, Dictionary<string, object>? metadata = null);
}

/// <summary>
/// Service for managing tasks in admin context.
/// Provides methods to query tasks across tenants with various filters.
/// </summary>
public class AdminTaskService : IAdminTaskService
{
    /// <summary>
    /// How long a task query or signal waits for a worker before giving up.
    /// Temporal otherwise waits about 30 seconds and then reports that no poller was seen.
    /// </summary>
    private static readonly TimeSpan WorkerCallTimeout = TimeSpan.FromSeconds(10);

    internal const string WorkerUnavailableMessage =
        "The task worker is not available. Start the agent worker and try again.";

    private readonly ITemporalGatewayFactory _temporalGatewayFactory;
    private readonly ILogger<AdminTaskService> _logger;

    public AdminTaskService(
        ITemporalGatewayFactory temporalGatewayFactory,
        ILogger<AdminTaskService> logger)
    {
        _temporalGatewayFactory = temporalGatewayFactory ?? throw new ArgumentNullException(nameof(temporalGatewayFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Retrieves task information by workflow ID.
    /// Closed tasks are rebuilt from Temporal history, so they load even when no worker polls the
    /// task's pinned agent version. Running tasks are queried; when no worker answers, the task is
    /// rebuilt from history and returned with <see cref="AdminTaskInfoResponse.WorkerUnavailable"/> set.
    /// </summary>
    public async Task<ServiceResult<AdminTaskInfoResponse>> GetTaskById(string workflowId)
    {
        if (string.IsNullOrWhiteSpace(workflowId))
        {
            _logger.LogWarning("Attempt to retrieve task with empty workflowId");
            return ServiceResult<AdminTaskInfoResponse>.BadRequest("WorkflowId cannot be empty");
        }

        try
        {
            _logger.LogInformation("Retrieving task with workflow ID: {WorkflowId}", LogSanitizer.Sanitize(workflowId));
            var agentNameFromId = WorkflowIdentifier.GetAgentName(WorkflowIdentifier.GetWorkflowType(workflowId));
            var client = await _temporalGatewayFactory.GetClientAsync(agentNameFromId);

            var workflowHandle = client.GetWorkflowHandle(workflowId);

            // Served by Temporal, no worker needed.
            var workflowDescription = await workflowHandle.DescribeAsync();

            if (workflowDescription.Status != WorkflowExecutionStatus.Running)
            {
                var closedTask = await BuildFromHistoryAsync(workflowHandle, workflowDescription);
                _logger.LogInformation("Retrieved closed task {WorkflowId} from history", LogSanitizer.Sanitize(workflowId));
                return ServiceResult<AdminTaskInfoResponse>.Success(closedTask);
            }

            AdminTaskInfoResponse response;
            try
            {
                response = await QueryRunningTaskAsync(workflowHandle, workflowDescription);
            }
            catch (WorkerUnavailableException ex)
            {
                _logger.LogWarning(
                    "Task worker is not available for {WorkflowId}; returning the task read-only from history. Error: {ErrorMessage}",
                    LogSanitizer.Sanitize(workflowId),
                    LogSanitizer.Sanitize(ex.InnerException?.Message ?? ex.Message));
                response = await BuildFromHistoryAsync(workflowHandle, workflowDescription);
                response.WorkerUnavailable = true;
            }

            _logger.LogInformation("Successfully retrieved task {WorkflowId}", LogSanitizer.Sanitize(workflowId));
            return ServiceResult<AdminTaskInfoResponse>.Success(response);
        }
        catch (Exception ex)
        {
            return TaskCallFailed<AdminTaskInfoResponse>(ex, workflowId, "retrieve task");
        }
    }

    /// <summary>
    /// Asks the worker for the live task state. Throws <see cref="WorkerUnavailableException"/>
    /// when no worker answers within <see cref="WorkerCallTimeout"/>.
    /// </summary>
    private static async Task<AdminTaskInfoResponse> QueryRunningTaskAsync(
        WorkflowHandle workflowHandle,
        WorkflowExecutionDescription workflowDescription)
    {
        var taskInfo = await CallWorkerAsync(
            workflowHandle.Id,
            token => workflowHandle.QueryAsync<object>(
                "GetTaskInfo",
                Array.Empty<object>(),
                new WorkflowQueryOptions
                {
                    Rpc = new RpcOptions { CancellationToken = token, Retry = false }
                }));

        var taskInfoJson = JsonSerializer.Serialize(taskInfo);
        var parsedTaskInfo = JsonSerializer.Deserialize<JsonElement>(
            taskInfoJson,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        string? title = parsedTaskInfo.TryGetProperty("Title", out var titleProp) ? titleProp.GetString() : null;
        string? description = parsedTaskInfo.TryGetProperty("Description", out var descProp) ? descProp.GetString() : null;
        string descriptionType = (parsedTaskInfo.TryGetProperty("DescriptionType", out var descTypeProp) && descTypeProp.ValueKind == JsonValueKind.String ? descTypeProp.GetString() : null) ?? Constants.DefaultTaskDescriptionType;
        string? participantId = parsedTaskInfo.TryGetProperty("ParticipantId", out var partProp) ? partProp.GetString() : null;

        string[]? availableActions = null;
        if (parsedTaskInfo.TryGetProperty("AvailableActions", out var actionsProp) && actionsProp.ValueKind == JsonValueKind.Array)
        {
            availableActions = actionsProp.EnumerateArray()
                .Where(a => a.ValueKind == JsonValueKind.String)
                .Select(a => a.GetString()!)
                .ToArray();
        }

        Dictionary<string, object>? metadata = null;
        if (parsedTaskInfo.TryGetProperty("Metadata", out var metadataProp) && metadataProp.ValueKind == JsonValueKind.Object)
        {
            metadata = JsonSerializer.Deserialize<Dictionary<string, object>>(metadataProp.GetRawText());
        }

        var response = MapWorkflowToTaskInfo(workflowDescription);
        response.Title = title ?? "Untitled Task";
        response.Description = description ?? "";
        response.DescriptionType = descriptionType;
        response.InitialWork = parsedTaskInfo.TryGetProperty("InitialWork", out var initialWorkProp) ? initialWorkProp.GetString() : null;
        response.FinalWork = parsedTaskInfo.TryGetProperty("FinalWork", out var finalWorkProp) ? finalWorkProp.GetString() : null;
        response.ParticipantId = participantId;
        response.IsCompleted = parsedTaskInfo.TryGetProperty("IsCompleted", out var completedProp) && completedProp.GetBoolean();
        response.TimedOut = parsedTaskInfo.TryGetProperty("TimedOut", out var timedOutProp) && timedOutProp.GetBoolean();
        response.AvailableActions = availableActions;
        response.PerformedAction = parsedTaskInfo.TryGetProperty("PerformedAction", out var actionProp) ? actionProp.GetString() : null;
        response.Comment = parsedTaskInfo.TryGetProperty("Comment", out var commentProp) ? commentProp.GetString() : null;
        response.Metadata = metadata;
        return response;
    }

    /// <summary>
    /// Builds the task from the workflow memo and history. Needs no worker.
    /// </summary>
    private static async Task<AdminTaskInfoResponse> BuildFromHistoryAsync(
        WorkflowHandle workflowHandle,
        WorkflowExecutionDescription workflowDescription)
    {
        var state = await TaskHistoryReader.ReadAsync(workflowHandle);

        var response = MapWorkflowToTaskInfo(workflowDescription);
        response.InitialWork = state.InitialWork;
        response.FinalWork = state.FinalWork;
        response.Metadata = state.Metadata;
        response.PerformedAction = state.PerformedAction;
        response.Comment = state.Comment;
        response.IsCompleted = state.IsCompleted;
        response.TimedOut = state.TimedOut;
        response.AvailableActions = response.AvailableActions is { Length: > 0 }
            ? response.AvailableActions
            : state.AvailableActions;
        return response;
    }

    /// <summary>
    /// Retrieves a paginated list of tasks with optional filtering.
    /// Uses CountWorkflow API for efficient total count and improved pagination logic.
    /// </summary>
    public async Task<ServiceResult<AdminPaginatedTasksResponse>> GetTasks(
        string tenantId,
        int? pageSize,
        string? pageToken,
        string? agentName,
        string? activationName,
        string? participantId,
        string? status)
    {
        _logger.LogInformation(
            "Retrieving paginated tasks - TenantId: {TenantId}, PageSize: {PageSize}, PageToken: {PageToken}, AgentName: {AgentName}, ActivationName: {ActivationName}, ParticipantId: {ParticipantId}, Status: {Status}",
            tenantId, pageSize ?? 20, pageToken ?? "null", agentName ?? "null", activationName ?? "null", participantId ?? "null", status ?? "null");

        // Validate page size
        var actualPageSize = pageSize ?? 20;
        if (actualPageSize <= 0 || actualPageSize > 100)
        {
            actualPageSize = 20;
        }

        try
        {
            // agentName is an optional filter here - the listing can span every agent in the tenant.
            var clients = new List<ITemporalClient>();
            await foreach (var resolvedClient in _temporalGatewayFactory.GetClientsForAgentAsync(agentName))
            {
                clients.Add(resolvedClient);
            }

            // Build base query with filters
            var queryParts = new List<string>
            {
                $"{Constants.TenantIdKey} = '{tenantId}'",
                "TaskQueue STARTS_WITH 'hitl_task:'"
            };

            // Add agentName filter if specified
            if (!string.IsNullOrEmpty(agentName))
            {
                queryParts.Add($"{Constants.AgentKey} = '{agentName}'");
            }

            // Add activationName filter if specified (maps to idPostfix)
            if (!string.IsNullOrEmpty(activationName))
            {
                queryParts.Add($"{Constants.IdPostfixKey} = '{activationName}'");
            }

            // Add participantId filter if specified
            if (!string.IsNullOrEmpty(participantId))
            {
                queryParts.Add($"{Constants.UserIdKey} = '{participantId}'");
            }

            // Add status filter if specified
            if (!string.IsNullOrEmpty(status))
            {
                queryParts.Add($"ExecutionStatus = '{status}'");
            }

            var listQuery = string.Join(" and ", queryParts);
            _logger.LogDebug("Executing paginated tasks query: {Query}", LogSanitizer.Sanitize(listQuery));

            // Get total count efficiently using CountWorkflow API if available
            int? totalCount = await GetWorkflowCountAsync(clients, listQuery);

            // Calculate pagination parameters
            int skipCount = 0;
            if (!string.IsNullOrEmpty(pageToken) && int.TryParse(pageToken, out var pageNumber))
            {
                skipCount = (pageNumber - 1) * actualPageSize;
            }

            // Fetch exactly what we need (no extra item needed since we have total count)
            var listOptions = new WorkflowListOptions
            {
                Limit = skipCount + actualPageSize
            };

            var allTasks = new List<AdminTaskInfoResponse>();
            var itemsProcessed = 0;
            var tasksSkipped = 0;

            foreach (var client in clients)
            {
                await foreach (var workflow in client.ListWorkflowsAsync(listQuery, listOptions))
                {
                    // Skip items for pagination
                    if (tasksSkipped < skipCount)
                    {
                        tasksSkipped++;
                        continue;
                    }

                    var taskInfo = MapWorkflowToTaskInfo(workflow);
                    allTasks.Add(taskInfo);
                    itemsProcessed++;

                    // Stop when we have exactly what we need
                    if (itemsProcessed >= actualPageSize)
                    {
                        break;
                    }
                }

                if (itemsProcessed >= actualPageSize)
                {
                    break;
                }
            }

            // Order by StartTime descending to get latest tasks first
            allTasks = allTasks.OrderByDescending(t => t.StartTime).ToList();

            // Calculate current page and determine if there's a next page using total count
            var currentPageNum = string.IsNullOrEmpty(pageToken) ? 1 : 
                (int.TryParse(pageToken, out var pageNum) ? pageNum : 1);

            bool hasNextPage;
            if (totalCount.HasValue)
            {
                // Use total count to determine next page - much more efficient!
                hasNextPage = (currentPageNum * actualPageSize) < totalCount.Value;
            }
            else
            {
                // Fallback: if no total count, assume there's a next page if we got a full page
                hasNextPage = allTasks.Count == actualPageSize;
            }

            string? nextPageToken = null;
            if (hasNextPage)
            {
                nextPageToken = (currentPageNum + 1).ToString();
            }

            var response = new AdminPaginatedTasksResponse
            {
                Tasks = allTasks,
                NextPageToken = nextPageToken,
                PageSize = actualPageSize,
                HasNextPage = hasNextPage,
                TotalCount = totalCount // Now efficiently retrieved
            };

            _logger.LogInformation("Retrieved {Count} tasks for page (Total: {TotalCount})", 
                allTasks.Count, LogSanitizer.Sanitize(totalCount?.ToString() ?? "unknown"));
            return ServiceResult<AdminPaginatedTasksResponse>.Success(response);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retrieve paginated tasks. Error: {ErrorMessage}", LogSanitizer.Sanitize(ex.Message));
            return ServiceResult<AdminPaginatedTasksResponse>.InternalServerError("Failed to retrieve tasks");
        }
    }

    /// <summary>
    /// Efficiently gets the total count of workflows matching the query using CountWorkflow API.
    /// Falls back to null if the API is not available or fails.
    /// </summary>
    private async Task<int?> GetWorkflowCountAsync(IReadOnlyList<ITemporalClient> clients, string listQuery)
    {
        var total = 0;
        var anySucceeded = false;

        foreach (var client in clients)
        {
            try
            {
                _logger.LogDebug("Executing count query: {CountQuery}", LogSanitizer.Sanitize(listQuery));
                var countResponse = await client.CountWorkflowsAsync(listQuery);
                _logger.LogDebug("CountWorkflow API returned: {Count}", countResponse.Count);
                total += (int)countResponse.Count;
                anySucceeded = true;
            }
            catch (NotSupportedException ex)
            {
                _logger.LogDebug("CountWorkflow API not supported in this Temporal version: {Message}", LogSanitizer.Sanitize(ex.Message));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to get workflow count using CountWorkflow API, continuing without total count");
            }
        }

        return anySucceeded ? total : null;
    }

    /// <summary>
    /// Maps a Temporal workflow execution to a task info response.
    /// Extracts available actions and admin-specific fields from the workflow memo.
    /// </summary>
    private static AdminTaskInfoResponse MapWorkflowToTaskInfo(WorkflowExecution workflow)
    {
        var taskTitle = ExtractMemoValue(workflow.Memo, Constants.TaskTitleKey) ?? "Untitled Task";
        var taskDescription = ExtractMemoValue(workflow.Memo, Constants.TaskDescriptionKey) ?? "";
        var taskDescriptionType = ExtractMemoValue(workflow.Memo, Constants.TaskDescriptionTypeKey) is { Length: > 0 } memoDescType ? memoDescType : Constants.DefaultTaskDescriptionType;
        var participantId = ExtractMemoValue(workflow.Memo, Constants.UserIdKey);
        var taskActionsStr = ExtractMemoValue(workflow.Memo, Constants.TaskActionsKey);
        var agentName = ExtractMemoValue(workflow.Memo, Constants.AgentKey);
        var activationName = ExtractMemoValue(workflow.Memo, Constants.IdPostfixKey);
        var tenantId = ExtractMemoValue(workflow.Memo, Constants.TenantIdKey);

        // Parse available actions from comma-separated string
        string[]? availableActions = null;
        if (!string.IsNullOrEmpty(taskActionsStr))
        {
            availableActions = taskActionsStr.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        return new AdminTaskInfoResponse
        {
            WorkflowId = workflow.Id,
            RunId = workflow.RunId,
            WorkflowStatus = workflow.Status.ToString(),
            Status = workflow.Status.ToString(),
            Title = taskTitle,
            Description = taskDescription,
            DescriptionType = taskDescriptionType,
            ParticipantId = participantId,
            AvailableActions = availableActions,
            StartTime = workflow.StartTime,
            CloseTime = workflow.CloseTime,
            AgentName = agentName,
            ActivationName = activationName,
            TenantId = tenantId
        };
    }

    /// <summary>
    /// Retrieves task statistics for a tenant within a date range.
    /// Uses CountWorkflow API for efficient counting when available.
    /// </summary>
    public async Task<ServiceResult<TaskStatisticsResponse>> GetTaskStatistics(
        string tenantId,
        DateTime? startDate,
        DateTime? endDate,
        string? participantId)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            _logger.LogWarning("Attempt to retrieve task statistics with empty tenantId");
            return ServiceResult<TaskStatisticsResponse>.BadRequest("TenantId cannot be empty");
        }

        if (!startDate.HasValue || !endDate.HasValue)
        {
            _logger.LogWarning("Attempt to retrieve task statistics without date range");
            return ServiceResult<TaskStatisticsResponse>.BadRequest("StartDate and EndDate are required");
        }

        if (startDate.Value > endDate.Value)
        {
            _logger.LogWarning("Invalid date range: startDate {StartDate} is after endDate {EndDate}", 
                startDate.Value, endDate.Value);
            return ServiceResult<TaskStatisticsResponse>.BadRequest("StartDate cannot be after EndDate");
        }

        try
        {
            _logger.LogInformation(
                "Retrieving task statistics - TenantId: {TenantId}, StartDate: {StartDate}, EndDate: {EndDate}, ParticipantId: {ParticipantId}",
                tenantId, startDate.Value, endDate.Value, participantId ?? "null");

            // Build base query with common filters
            var baseQueryParts = new List<string>
            {
                $"{Constants.TenantIdKey} = '{tenantId}'",
                "TaskQueue STARTS_WITH 'hitl_task:'", // Filter for Task Workflows only
                $"StartTime >= '{startDate.Value:yyyy-MM-ddTHH:mm:ssZ}'",
                $"StartTime <= '{endDate.Value:yyyy-MM-ddTHH:mm:ssZ}'"
            };

            // Add participantId filter if specified
            if (!string.IsNullOrEmpty(participantId))
            {
                baseQueryParts.Add($"{Constants.UserIdKey} = '{participantId}'");
            }

            var baseQuery = string.Join(" and ", baseQueryParts);
            _logger.LogDebug("Base statistics query: {Query}", LogSanitizer.Sanitize(baseQuery));

            // Try to use CountWorkflow API for efficient statistics
            var statistics = await GetTaskStatisticsUsingCountApi(tenantId, baseQuery);
            if (statistics != null)
            {
                return ServiceResult<TaskStatisticsResponse>.Success(statistics);
            }

            // Fallback to the original method if CountWorkflow API is not available
            _logger.LogDebug("CountWorkflow API not available, falling back to listing workflows");
            return await GetTaskStatisticsUsingList(tenantId, baseQuery);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retrieve task statistics. Error: {ErrorMessage}", LogSanitizer.Sanitize(ex.Message));
            return ServiceResult<TaskStatisticsResponse>.InternalServerError("Failed to retrieve task statistics");
        }
    }

    /// <summary>
    /// Attempts to get task statistics using the efficient CountWorkflow API with GROUP BY.
    /// Returns null if the API is not available or fails.
    /// </summary>
    private async Task<TaskStatisticsResponse?> GetTaskStatisticsUsingCountApi(string tenantId, string baseQuery)
    {
        try
        {
            _logger.LogDebug("Using CountWorkflow API with GROUP BY for statistics");

            // Use GROUP BY to get all status counts in a single query - much more efficient!
            var groupedQuery = $"{baseQuery} GROUP BY ExecutionStatus";
            int totalCount = 0;
            var groups = new List<WorkflowExecutionCount.AggregationGroup>();

            await foreach (var client in _temporalGatewayFactory.GetClientsAsync(tenantId))
            {
                var countResponse = await client.CountWorkflowsAsync(groupedQuery);
                totalCount += (int)countResponse.Count;
                groups.AddRange(countResponse.Groups);
            }



            // Parse groups to extract counts by status
            int pending = 0;
            int completed = 0;
            int cancelled = 0;

            foreach (var group in groups)
            {
                if (group.GroupValues.Count > 0)
                {
                    var statusValue = group.GroupValues.FirstOrDefault();
                    var groupCount = (int)group.Count;

                    switch (statusValue)
                    {
                        case "Running":
                            pending += groupCount;
                            break;
                        case "Completed":
                            completed += groupCount;
                            break;
                        case "Canceled":
                        case "Terminated":
                        case "Failed":
                            cancelled += groupCount;
                            break;
                    }
                }
            }

            // For timed out tasks, we still need to query individual workflows since it's stored in memo
            var timedOut = await GetTimedOutCountUsingList(tenantId, baseQuery);

            var response = new TaskStatisticsResponse
            {
                Pending = pending,
                Completed = completed,
                TimedOut = timedOut,
                Cancelled = cancelled,
                Total = totalCount
            };

            _logger.LogInformation(
                "Task statistics retrieved using CountWorkflow API with GROUP BY - Total: {Total}, Pending: {Pending}, Completed: {Completed}, TimedOut: {TimedOut}, Cancelled: {Cancelled}",
                totalCount, pending, completed, timedOut, cancelled);

            return response;
        }
        catch (NotSupportedException ex)
        {
            _logger.LogDebug("CountWorkflow API not supported in this Temporal version: {Message}", LogSanitizer.Sanitize(ex.Message));
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to get statistics using CountWorkflow API, will fallback to list method");
            return null;
        }
    }

    /// <summary>
    /// Gets timed out task count by examining workflow memos.
    /// This requires listing workflows since timedOut is stored in memo, not as execution status.
    /// </summary>
    private async Task<int> GetTimedOutCountUsingList(string tenantId, string baseQuery)
    {
        try
        {
            var listOptions = new WorkflowListOptions { Limit = 1000 }; // Reasonable limit for timeout check
            int timedOut = 0;

            await foreach (var client in _temporalGatewayFactory.GetClientsAsync(tenantId))
            {
                await foreach (var workflow in client.ListWorkflowsAsync(baseQuery, listOptions))
                {
                    var timedOutStr = ExtractMemoValue(workflow.Memo, "timedOut");
                    bool isTimedOut = !string.IsNullOrEmpty(timedOutStr) &&
                                      (timedOutStr.ToLower() == "true" || timedOutStr == "True");
                    if (isTimedOut)
                    {
                        timedOut++;
                    }
                }
            }

            return timedOut;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to get timed out count, returning 0");
            return 0;
        }
    }

    /// <summary>
    /// Fallback method to get task statistics by listing all workflows.
    /// Used when CountWorkflow API is not available.
    /// </summary>
    private async Task<ServiceResult<TaskStatisticsResponse>> GetTaskStatisticsUsingList(string tenantId, string baseQuery)
    {
        var listOptions = new WorkflowListOptions
        {
            Limit = 10000 // Set a reasonable limit for statistics gathering
        };

        // Initialize counters
        int pending = 0;
        int completed = 0;
        int timedOut = 0;
        int cancelled = 0;
        int total = 0;

        await foreach (var client in _temporalGatewayFactory.GetClientsAsync(tenantId))
        {
            await foreach (var workflow in client.ListWorkflowsAsync(baseQuery, listOptions))
            {
                total++;

                // Categorize based on workflow status and timedOut flag
                var status = workflow.Status.ToString();

                // Check if task timed out (from memo)
                var timedOutStr = ExtractMemoValue(workflow.Memo, "timedOut");
                bool isTimedOut = !string.IsNullOrEmpty(timedOutStr) &&
                                  (timedOutStr.ToLower() == "true" || timedOutStr == "True");

                if (isTimedOut)
                {
                    timedOut++;
                }
                else if (status == "Running")
                {
                    pending++;
                }
                else if (status == "Completed")
                {
                    completed++;
                }
                else
                {
                    cancelled++;
                }
            }
        }

        var response = new TaskStatisticsResponse
        {
            Pending = pending,
            Completed = completed,
            TimedOut = timedOut,
            Cancelled = cancelled,
            Total = total
        };

        _logger.LogInformation(
            "Task statistics retrieved using list method - Total: {Total}, Pending: {Pending}, Completed: {Completed}, TimedOut: {TimedOut}, Cancelled: {Cancelled}",
            total, pending, completed, timedOut, cancelled);

        return ServiceResult<TaskStatisticsResponse>.Success(response);
    }

    /// <summary>
    /// Counts task workflows started in [startDate, endDateExclusive), grouped by agent and activation name.
    /// Temporal's Count API can only group by ExecutionStatus, so workflows are listed and grouped here.
    /// </summary>
    public async Task<ServiceResult<Dictionary<(string AgentName, string ActivationName), int>>> GetTaskCountsByActivation(
        string tenantId,
        DateTime startDate,
        DateTime endDateExclusive)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            return ServiceResult<Dictionary<(string AgentName, string ActivationName), int>>.BadRequest("TenantId cannot be empty");
        }

        try
        {
            var query = string.Join(" and ",
                $"{Constants.TenantIdKey} = '{tenantId}'",
                "TaskQueue STARTS_WITH 'hitl_task:'",
                $"StartTime >= '{startDate:yyyy-MM-ddTHH:mm:ssZ}'",
                $"StartTime < '{endDateExclusive:yyyy-MM-ddTHH:mm:ssZ}'");

            var counts = new Dictionary<(string AgentName, string ActivationName), int>();

            await foreach (var client in _temporalGatewayFactory.GetClientsAsync(tenantId))
            {
                await foreach (var workflow in client.ListWorkflowsAsync(query))
                {
                    var key = (
                        ExtractMemoValue(workflow.Memo, Constants.AgentKey) ?? string.Empty,
                        ExtractMemoValue(workflow.Memo, Constants.IdPostfixKey) ?? string.Empty);
                    counts[key] = counts.GetValueOrDefault(key) + 1;
                }
            }

            return ServiceResult<Dictionary<(string AgentName, string ActivationName), int>>.Success(counts);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to count tasks by activation. Error: {ErrorMessage}", LogSanitizer.Sanitize(ex.Message));
            return ServiceResult<Dictionary<(string AgentName, string ActivationName), int>>.InternalServerError("Failed to count tasks");
        }
    }

    /// <summary>
    /// Updates the draft work for a task.
    /// </summary>
    public async Task<ServiceResult<object>> UpdateDraft(string workflowId, string updatedDraft)
    {
        if (string.IsNullOrWhiteSpace(workflowId))
        {
            _logger.LogWarning("Attempt to update draft with empty workflowId");
            return ServiceResult<object>.BadRequest("WorkflowId cannot be empty");
        }

        try
        {
            _logger.LogInformation("Updating draft for task {WorkflowId}", LogSanitizer.Sanitize(workflowId));
            var client = await _temporalGatewayFactory.GetClientAsync(WorkflowIdentifier.GetAgentName(WorkflowIdentifier.GetWorkflowType(workflowId)));

            var workflowHandle = client.GetWorkflowHandle(workflowId);

            await CallWorkerAsync(
                workflowId,
                token => workflowHandle.SignalAsync(
                    "UpdateDraft",
                    new object[] { updatedDraft },
                    new WorkflowSignalOptions
                    {
                        Rpc = new RpcOptions { CancellationToken = token, Retry = false }
                    }));

            _logger.LogInformation("Successfully updated draft for task {WorkflowId}", LogSanitizer.Sanitize(workflowId));
            return ServiceResult<object>.Success(new { message = "Draft updated successfully" });
        }
        catch (Exception ex)
        {
            return TaskCallFailed<object>(ex, workflowId, "update draft");
        }
    }

    /// <summary>
    /// Merges metadata into a task without completing it.
    /// </summary>
    public async Task<ServiceResult<object>> UpdateMetadata(string workflowId, Dictionary<string, object> metadata)
    {
        if (string.IsNullOrWhiteSpace(workflowId))
        {
            _logger.LogWarning("Attempt to update metadata with empty workflowId");
            return ServiceResult<object>.BadRequest("WorkflowId cannot be empty");
        }

        if (metadata == null || metadata.Count == 0)
        {
            _logger.LogWarning("Attempt to update metadata with empty metadata for task {WorkflowId}", LogSanitizer.Sanitize(workflowId));
            return ServiceResult<object>.BadRequest("Metadata must contain at least one entry");
        }

        try
        {
            _logger.LogInformation(
                "Updating metadata for task {WorkflowId} with {MetadataKeyCount} keys",
                LogSanitizer.Sanitize(workflowId),
                metadata.Count);
            var client = await _temporalGatewayFactory.GetClientAsync(WorkflowIdentifier.GetAgentName(WorkflowIdentifier.GetWorkflowType(workflowId)));

            var workflowHandle = client.GetWorkflowHandle(workflowId);
            await CallWorkerAsync(
                workflowId,
                token => workflowHandle.SignalAsync(
                    "UpdateMetadata",
                    new object[] { metadata },
                    new WorkflowSignalOptions
                    {
                        Rpc = new RpcOptions { CancellationToken = token, Retry = false }
                    }));

            _logger.LogInformation("Successfully updated metadata for task {WorkflowId}", LogSanitizer.Sanitize(workflowId));
            return ServiceResult<object>.Success(new { message = "Metadata updated successfully" });
        }
        catch (Exception ex)
        {
            return TaskCallFailed<object>(ex, workflowId, "update metadata");
        }
    }

    /// <summary>
    /// Performs an action on a task with an optional comment.
    /// </summary>
    public async Task<ServiceResult<object>> PerformAction(
        string workflowId,
        string action,
        string? comment,
        Dictionary<string, object>? metadata = null)
    {
        if (string.IsNullOrWhiteSpace(workflowId))
        {
            _logger.LogWarning("Attempt to perform action with empty workflowId");
            return ServiceResult<object>.BadRequest("WorkflowId cannot be empty");
        }

        if (string.IsNullOrWhiteSpace(action))
        {
            _logger.LogWarning("Attempt to perform action with empty action for task {WorkflowId}", LogSanitizer.Sanitize(workflowId));
            return ServiceResult<object>.BadRequest("Action cannot be empty");
        }

        try
        {
            _logger.LogInformation(
                "Performing action '{Action}' on task {WorkflowId} with comment: {Comment}, metadata keys: {MetadataKeyCount}",
                LogSanitizer.Sanitize(action),
                LogSanitizer.Sanitize(workflowId),
                LogSanitizer.Sanitize(comment ?? "(none)"),
                metadata?.Count ?? 0);
            var client = await _temporalGatewayFactory.GetClientAsync(WorkflowIdentifier.GetAgentName(WorkflowIdentifier.GetWorkflowType(workflowId)));

            var workflowHandle = client.GetWorkflowHandle(workflowId);

            var actionRequest = new { Action = action, Comment = comment, Metadata = metadata };
            await CallWorkerAsync(
                workflowId,
                token => workflowHandle.SignalAsync(
                    "PerformAction",
                    new object[] { actionRequest },
                    new WorkflowSignalOptions
                    {
                        Rpc = new RpcOptions { CancellationToken = token, Retry = false }
                    }));

            _logger.LogInformation("Successfully performed action '{Action}' on task {WorkflowId}", LogSanitizer.Sanitize(action), LogSanitizer.Sanitize(workflowId));
            return ServiceResult<object>.Success(new { message = $"Action '{action}' performed successfully" });
        }
        catch (Exception ex)
        {
            return TaskCallFailed<object>(ex, workflowId, "perform action");
        }
    }

    /// <summary>
    /// Runs a workflow query or signal that must be picked up by a worker.
    /// A missing worker is reported as <see cref="WorkerUnavailableException"/> instead of waiting
    /// for Temporal's default poller timeout. Tests may pass a shorter timeout.
    /// </summary>
    internal static async Task<T> CallWorkerAsync<T>(
        string workflowId,
        Func<CancellationToken, Task<T>> call,
        TimeSpan? timeout = null)
    {
        using var timeoutSource = new CancellationTokenSource(timeout ?? WorkerCallTimeout);
        try
        {
            return await call(timeoutSource.Token);
        }
        catch (Exception ex) when (IsWorkerUnavailable(ex) || IsTimedOutCall(ex, timeoutSource.Token))
        {
            throw new WorkerUnavailableException(workflowId, ex);
        }
    }

    private static async Task CallWorkerAsync(string workflowId, Func<CancellationToken, Task> call)
    {
        await CallWorkerAsync(workflowId, async token =>
        {
            await call(token);
            return true;
        });
    }

    internal ServiceResult<T> WorkerUnavailable<T>(string workflowId, Exception ex)
    {
        _logger.LogWarning(
            "Task worker is not available for {WorkflowId}. Error: {ErrorMessage}",
            LogSanitizer.Sanitize(workflowId),
            LogSanitizer.Sanitize(ex.InnerException?.Message ?? ex.Message));
        return ServiceResult<T>.ServiceUnavailable(WorkerUnavailableMessage);
    }

    /// <summary>
    /// Maps a failed task read or signal to a status code and logs it once:
    /// no worker → 503, closed workflow → 409, unknown workflow → 404, malformed ID → 400, anything else → 500.
    /// </summary>
    internal ServiceResult<T> TaskCallFailed<T>(Exception ex, string workflowId, string operation)
    {
        switch (ex)
        {
            case WorkerUnavailableException:
                return WorkerUnavailable<T>(workflowId, ex);
            case RpcException { Code: RpcException.StatusCode.NotFound } closed
                when closed.Message.Contains("already completed", StringComparison.OrdinalIgnoreCase):
                _logger.LogInformation("Task {WorkflowId} is already closed; cannot {Operation}",
                    LogSanitizer.Sanitize(workflowId), operation);
                return ServiceResult<T>.Conflict("Task is already closed");
            case RpcException { Code: RpcException.StatusCode.NotFound }:
                _logger.LogInformation("Task {WorkflowId} not found while trying to {Operation}",
                    LogSanitizer.Sanitize(workflowId), operation);
                return ServiceResult<T>.NotFound("Task not found");
            case InvalidWorkflowIdentifierException:
                _logger.LogWarning("Invalid task ID {WorkflowId}: {ErrorMessage}",
                    LogSanitizer.Sanitize(workflowId), LogSanitizer.Sanitize(ex.Message));
                return ServiceResult<T>.BadRequest($"Invalid task ID: {ex.Message}");
            default:
                _logger.LogError(ex, "Failed to {Operation} for task {WorkflowId}. Error: {ErrorMessage}",
                    operation, LogSanitizer.Sanitize(workflowId), LogSanitizer.Sanitize(ex.Message));
                return ServiceResult<T>.InternalServerError($"Failed to {operation}");
        }
    }

    /// <summary>
    /// Temporal reports a missing poller as an <see cref="RpcException"/> whose message currently
    /// contains "no poller" or "worker may be down". The SDK has no dedicated type for that case.
    /// <see cref="RpcException.StatusCode.FailedPrecondition"/> is also used for other query
    /// rejections, so the status code alone is not specific enough.
    /// </summary>
    private static bool IsWorkerUnavailable(Exception exception)
    {
        for (var current = exception; current != null; current = current.InnerException)
        {
            var message = current.Message;
            if (message.Contains("no poller", StringComparison.OrdinalIgnoreCase)
                || message.Contains("worker may be down", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// True only when this call was ended by our timeout. A late application error that happens
    /// to be thrown after the timeout has already fired is left alone.
    /// Client-side cancel is an <see cref="OperationCanceledException"/>. A gRPC cancel is an
    /// <see cref="RpcException"/> with <see cref="RpcException.StatusCode.Cancelled"/>.
    /// </summary>
    private static bool IsTimedOutCall(Exception exception, CancellationToken timeoutToken)
    {
        if (!timeoutToken.IsCancellationRequested)
        {
            return false;
        }

        for (var current = exception; current != null; current = current.InnerException)
        {
            if (current is OperationCanceledException)
            {
                return true;
            }

            if (current is RpcException rpc && rpc.Code == RpcException.StatusCode.Cancelled)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Extracts a value from the workflow memo dictionary.
    /// </summary>
    private static string? ExtractMemoValue(IReadOnlyDictionary<string, Temporalio.Converters.IEncodedRawValue> memo, string key)
    {
        return TemporalMemoDecoder.GetString(memo, key);
    }

    /// <summary>
    /// Raised when a task query or signal cannot be dispatched because no worker is polling.
    /// </summary>
    internal sealed class WorkerUnavailableException : Exception
    {
        public WorkerUnavailableException(string workflowId, Exception inner)
            : base($"Task worker is not available for {workflowId}", inner)
        {
        }
    }
}
