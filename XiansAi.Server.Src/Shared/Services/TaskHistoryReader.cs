using System.Text.Json;
using Temporalio.Api.Common.V1;
using Temporalio.Api.Enums.V1;
using Temporalio.Client;
using Temporalio.Converters;

namespace Shared.Services;

/// <summary>
/// Task state rebuilt from a task workflow's history, without asking a worker.
/// </summary>
public sealed class TaskHistoryState
{
    public string? InitialWork { get; set; }
    public string? FinalWork { get; set; }
    public Dictionary<string, object>? Metadata { get; set; }
    public string[]? AvailableActions { get; set; }
    public string? PerformedAction { get; set; }
    public string? Comment { get; set; }
    public bool IsCompleted { get; set; }
    public bool TimedOut { get; set; }
}

/// <summary>
/// A signal received by a task workflow, in history order.
/// </summary>
public sealed record TaskSignal(string Name, JsonElement? Payload);

/// <summary>
/// Rebuilds HITL task state from Temporal workflow history.
/// A query needs a worker to replay the workflow, but history is served by Temporal itself,
/// so this works after the worker for the task's pinned version has been removed.
/// The rules mirror Xians.Lib <c>TaskWorkflow</c>: the start input sets the draft, metadata and
/// actions; <c>UpdateDraft</c>, <c>UpdateMetadata</c> and <c>PerformAction</c> signals change them
/// in order; the workflow result, when there is one, is the final word.
/// </summary>
public static class TaskHistoryReader
{
    internal static readonly string[] DefaultActions = ["approve", "reject"];

    internal const string UpdateDraftSignal = "UpdateDraft";
    internal const string UpdateMetadataSignal = "UpdateMetadata";
    internal const string PerformActionSignal = "PerformAction";

    /// <summary>
    /// Fetches the workflow history and rebuilds the task state from it.
    /// </summary>
    public static async Task<TaskHistoryState> ReadAsync(WorkflowHandle handle, CancellationToken cancellationToken = default)
    {
        var converter = handle.Client.Options.DataConverter;
        var history = await handle.FetchHistoryAsync(new WorkflowHistoryEventFetchOptions
        {
            Rpc = new RpcOptions { CancellationToken = cancellationToken }
        });

        JsonElement? request = null;
        JsonElement? result = null;
        var signals = new List<TaskSignal>();

        foreach (var historyEvent in history.Events)
        {
            switch (historyEvent.EventType)
            {
                case EventType.WorkflowExecutionStarted:
                    request = await DecodeFirstAsync(converter, historyEvent.WorkflowExecutionStartedEventAttributes.Input);
                    break;
                case EventType.WorkflowExecutionSignaled:
                    var signal = historyEvent.WorkflowExecutionSignaledEventAttributes;
                    signals.Add(new TaskSignal(signal.SignalName, await DecodeFirstAsync(converter, signal.Input)));
                    break;
                case EventType.WorkflowExecutionCompleted:
                    result = await DecodeFirstAsync(converter, historyEvent.WorkflowExecutionCompletedEventAttributes.Result);
                    break;
            }
        }

        return Rebuild(request, signals, result);
    }

    /// <summary>
    /// Rebuilds task state from the decoded start input, signals and result.
    /// Fields that are missing (for example on results written by older Xians.Lib versions) stay as
    /// rebuilt from the signals, or null.
    /// </summary>
    public static TaskHistoryState Rebuild(JsonElement? request, IEnumerable<TaskSignal> signals, JsonElement? result)
    {
        var state = new TaskHistoryState();

        if (request is { ValueKind: JsonValueKind.Object } input)
        {
            state.InitialWork = GetString(input, "DraftWork");
            state.FinalWork = state.InitialWork;
            MergeMetadata(state, GetProperty(input, "Metadata"));
            state.AvailableActions = GetStringArray(input, "Actions");
        }

        foreach (var signal in signals)
        {
            switch (signal.Name)
            {
                case UpdateDraftSignal:
                    if (signal.Payload is { ValueKind: JsonValueKind.String } draft)
                    {
                        state.FinalWork = draft.GetString();
                    }
                    break;
                case UpdateMetadataSignal:
                    MergeMetadata(state, signal.Payload);
                    break;
                case PerformActionSignal:
                    if (signal.Payload is { ValueKind: JsonValueKind.Object } action)
                    {
                        state.PerformedAction = GetString(action, "Action");
                        state.Comment = GetString(action, "Comment");
                        MergeMetadata(state, GetProperty(action, "Metadata"));
                        state.IsCompleted = true;
                    }
                    break;
            }
        }

        if (result is { ValueKind: JsonValueKind.Object } output)
        {
            ApplyResult(state, output);
        }

        if (state.AvailableActions is not { Length: > 0 })
        {
            state.AvailableActions = DefaultActions;
        }

        return state;
    }

    private static void ApplyResult(TaskHistoryState state, JsonElement result)
    {
        if (TryGetProperty(result, "InitialWork", out var initialWork))
        {
            state.InitialWork = AsString(initialWork);
        }
        if (TryGetProperty(result, "FinalWork", out var finalWork))
        {
            state.FinalWork = AsString(finalWork);
        }
        if (TryGetProperty(result, "PerformedAction", out var performedAction))
        {
            state.PerformedAction = AsString(performedAction);
        }
        if (TryGetProperty(result, "Comment", out var comment))
        {
            state.Comment = AsString(comment);
        }
        if (TryGetProperty(result, "Completed", out var completed) && completed.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            state.IsCompleted = completed.GetBoolean();
        }
        if (TryGetProperty(result, "TimedOut", out var timedOut) && timedOut.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            state.TimedOut = timedOut.GetBoolean();
        }
        if (TryGetProperty(result, "Metadata", out var metadata))
        {
            state.Metadata = null;
            MergeMetadata(state, metadata);
        }
    }

    private static void MergeMetadata(TaskHistoryState state, JsonElement? metadata)
    {
        if (metadata is not { ValueKind: JsonValueKind.Object } values)
        {
            return;
        }

        foreach (var entry in values.EnumerateObject())
        {
            state.Metadata ??= new Dictionary<string, object>();
            state.Metadata[entry.Name] = entry.Value.Clone();
        }
    }

    private static async Task<JsonElement?> DecodeFirstAsync(DataConverter converter, Payloads? payloads)
    {
        Payload? payload = payloads?.Payloads_.FirstOrDefault();
        if (payload == null)
        {
            return null;
        }

        return await converter.ToValueAsync<JsonElement?>(payload);
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static JsonElement? GetProperty(JsonElement element, string name)
        => TryGetProperty(element, name, out var value) ? value : null;

    private static string? GetString(JsonElement element, string name)
        => TryGetProperty(element, name, out var value) ? AsString(value) : null;

    private static string? AsString(JsonElement value)
        => value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string[]? GetStringArray(JsonElement element, string name)
    {
        if (!TryGetProperty(element, name, out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        return value.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString()!)
            .ToArray();
    }
}
