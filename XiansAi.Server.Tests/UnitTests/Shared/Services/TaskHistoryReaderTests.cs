using System.Text.Json;
using Shared.Services;
using Xunit;

namespace Tests.UnitTests.Shared.Services;

/// <summary>
/// Task state rebuilt from history must match what the Xians.Lib TaskWorkflow would answer
/// to GetTaskInfo, so closed tasks load without a worker.
/// </summary>
public class TaskHistoryReaderTests
{
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static TaskSignal Signal(string name, string json) => new(name, Json(json));

    [Fact]
    public void Rebuild_CompletedTask_UsesTheWorkflowResult()
    {
        var state = TaskHistoryReader.Rebuild(
            Json("""{"Title":"t","Description":"d","DraftWork":"draft","Actions":["approve","reject","hold"]}"""),
            [Signal("UpdateDraft", "\"edited\""), Signal("PerformAction", """{"Action":"approve","Comment":"ok"}""")],
            Json("""{"InitialWork":"draft","FinalWork":"edited","PerformedAction":"approve","Comment":"ok","TimedOut":false,"Completed":true,"Metadata":{"k":"v"}}"""));

        Assert.Equal("draft", state.InitialWork);
        Assert.Equal("edited", state.FinalWork);
        Assert.Equal("approve", state.PerformedAction);
        Assert.Equal("ok", state.Comment);
        Assert.True(state.IsCompleted);
        Assert.False(state.TimedOut);
        Assert.Equal(["approve", "reject", "hold"], state.AvailableActions!);
        Assert.Equal("v", ((JsonElement)state.Metadata!["k"]).GetString());
    }

    [Fact]
    public void Rebuild_TimedOutTask_ReportsTimedOutAndNoAction()
    {
        var state = TaskHistoryReader.Rebuild(
            Json("""{"DraftWork":"draft"}"""),
            [],
            Json("""{"InitialWork":"draft","FinalWork":"draft","PerformedAction":null,"Comment":null,"TimedOut":true,"Completed":false}"""));

        Assert.True(state.TimedOut);
        Assert.False(state.IsCompleted);
        Assert.Null(state.PerformedAction);
        Assert.Equal("draft", state.FinalWork);
    }

    [Fact]
    public void Rebuild_TerminatedTask_UsesTheLatestDraftFromSignals()
    {
        var state = TaskHistoryReader.Rebuild(
            Json("""{"DraftWork":"v1"}"""),
            [Signal("UpdateDraft", "\"v2\""), Signal("UpdateDraft", "\"v3\"")],
            result: null);

        Assert.Equal("v1", state.InitialWork);
        Assert.Equal("v3", state.FinalWork);
        Assert.False(state.IsCompleted);
        Assert.Null(state.PerformedAction);
    }

    [Fact]
    public void Rebuild_MergesMetadataInSignalOrder()
    {
        var state = TaskHistoryReader.Rebuild(
            Json("""{"Metadata":{"a":"start","b":"start"}}"""),
            [
                Signal("UpdateMetadata", """{"a":"first"}"""),
                Signal("UpdateMetadata", """{"a":"second","c":"new"}"""),
                Signal("PerformAction", """{"Action":"reject","Comment":null,"Metadata":{"b":"action"}}""")
            ],
            result: null);

        Assert.Equal("second", ((JsonElement)state.Metadata!["a"]).GetString());
        Assert.Equal("action", ((JsonElement)state.Metadata!["b"]).GetString());
        Assert.Equal("new", ((JsonElement)state.Metadata!["c"]).GetString());
        Assert.Equal("reject", state.PerformedAction);
        Assert.True(state.IsCompleted);
    }

    [Fact]
    public void Rebuild_OldResultWithMissingFields_KeepsSignalValues()
    {
        var state = TaskHistoryReader.Rebuild(
            Json("""{"DraftWork":"draft"}"""),
            [Signal("PerformAction", """{"Action":"approve","Comment":"fine"}""")],
            Json("""{"FinalWork":"draft"}"""));

        Assert.Equal("approve", state.PerformedAction);
        Assert.Equal("fine", state.Comment);
        Assert.True(state.IsCompleted);
        Assert.False(state.TimedOut);
    }

    [Fact]
    public void Rebuild_ReadsCamelCasePayloads()
    {
        var state = TaskHistoryReader.Rebuild(
            Json("""{"draftWork":"draft"}"""),
            [Signal("PerformAction", """{"action":"approve","comment":"c"}""")],
            result: null);

        Assert.Equal("draft", state.InitialWork);
        Assert.Equal("approve", state.PerformedAction);
        Assert.Equal("c", state.Comment);
    }

    [Fact]
    public void Rebuild_WithoutActions_DefaultsToApproveAndReject()
    {
        var state = TaskHistoryReader.Rebuild(Json("""{"Actions":[]}"""), [], result: null);

        Assert.Equal(["approve", "reject"], state.AvailableActions!);
    }

    [Fact]
    public void Rebuild_IgnoresUnknownSignals()
    {
        var state = TaskHistoryReader.Rebuild(
            Json("""{"DraftWork":"draft"}"""),
            [Signal("SomethingElse", """{"Action":"approve"}""")],
            result: null);

        Assert.Equal("draft", state.FinalWork);
        Assert.Null(state.PerformedAction);
        Assert.False(state.IsCompleted);
    }
}
