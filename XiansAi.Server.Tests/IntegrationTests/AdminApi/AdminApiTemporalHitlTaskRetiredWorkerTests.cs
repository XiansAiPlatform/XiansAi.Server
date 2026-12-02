using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Features.WebApi.Models;
using Tests.TestUtils;
using Xians.Lib.Agents.Core;
using Xians.Lib.Agents.Messaging;
using Xians.Lib.Agents.Workflows.Models;
using Xunit;

namespace Tests.IntegrationTests.AdminApi;

/// <summary>
/// Issue #707: task workflows are pinned to the agent version that started them, and that
/// version's worker is removed after a release. Reading the task must not need the worker.
/// A Xians.Lib agent creates two tasks; one is approved and one is left running with an edited
/// draft. The worker is then stopped and both tasks are read through the Admin API.
/// </summary>
[Collection(AdminApiTemporalCollection.Name)]
public class AdminApiTemporalHitlTaskRetiredWorkerTests : AdminApiTemporalIntegrationTestBase
{
    public AdminApiTemporalHitlTaskRetiredWorkerTests(MongoDbFixture mongoDbFixture, TemporalFixture temporalFixture)
        : base(mongoDbFixture, temporalFixture)
    {
    }

    [Fact]
    public async Task HitlTask_WhenTheWorkerIsGone_TasksStillLoad()
    {
        var tenantId = $"test-tenant-{Guid.NewGuid()}";
        await ConfigureAdminApiClientAsync(tenantId);
        await CreateTestTenantAsync(tenantId);
        BindTenantContext(tenantId, _adminUserId!);

        var agentName = $"HITLRetired {Guid.NewGuid():N}";
        const string activationName = "front-desk";
        var doneName = $"done-{Guid.NewGuid():N}"[..12];
        var openName = $"open-{Guid.NewGuid():N}"[..12];
        var doneTaskId = $"{tenantId}:{agentName}:Task Workflow:{activationName}--{doneName}";
        var openTaskId = $"{tenantId}:{agentName}:Task Workflow:{activationName}--{openName}";
        var tasksPath = $"/api/v1/admin/tenants/{tenantId}/tasks";

        var host = await LibAgentWorkflowHost.StartAsync(
            _factory.Server,
            Temporal.TargetHost,
            Temporal.Namespace,
            tenantId,
            _adminUserId!);
        string activationId;
        try
        {
            var agent = host.RegisterTemplate(agentName, "Creates HITL tasks for the retired-worker test", enableTasks: true);
            agent.Workflows.DefineCustom<HitlReviewWorkflow>(
                new WorkflowOptions { Activable = false },
                typeName: $"{agentName}:Review");
            agent.Workflows.DefineSupervisor().OnUserChatMessage(StartReviewAsync);

            await host.StartWorkersAsync(agent);
            await WaitForTemplateAsync(agentName);
            await DeployLibTemplateAsync(tenantId, agentName);
            activationId = await ActivateLibAgentAsync(tenantId, agentName, activationName);

            await AssertAgentRepliesWithAsync(tenantId, agentName, activationName, $"waiting:{doneName}", userText: doneName);
            await AssertAgentRepliesWithAsync(tenantId, agentName, activationName, $"waiting:{openName}", userText: openName);
            await WaitForTaskAsync(doneTaskId, json => json.GetProperty("status").GetString() == "Running");
            await WaitForTaskAsync(openTaskId, json => json.GetProperty("status").GetString() == "Running");

            Assert.Equal(HttpStatusCode.OK, (await PutAsJsonAsync(
                $"{tasksPath}/draft?taskId={Uri.EscapeDataString(doneTaskId)}",
                new UpdateDraftRequest { UpdatedDraft = $"final:{doneName}" })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await PutAsJsonAsync(
                $"{tasksPath}/metadata?taskId={Uri.EscapeDataString(doneTaskId)}",
                new UpdateMetadataRequest { Metadata = new Dictionary<string, object> { ["source"] = "retired-test" } })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await PostAsJsonAsync(
                $"{tasksPath}/actions?taskId={Uri.EscapeDataString(doneTaskId)}",
                new PerformActionRequest { Action = "approve", Comment = "ship it" })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await PutAsJsonAsync(
                $"{tasksPath}/draft?taskId={Uri.EscapeDataString(openTaskId)}",
                new UpdateDraftRequest { UpdatedDraft = $"wip:{openName}" })).StatusCode);

            await WaitForTaskAsync(doneTaskId, json => json.GetProperty("status").GetString() == "Completed");
            await WaitForTaskAsync(openTaskId, json => json.GetProperty("finalWork").GetString() == $"wip:{openName}");
        }
        finally
        {
            // Retire the worker, as the worker controller does after a release.
            await host.DisposeAsync();
        }

        // Completed task: full details, straight from history, without waiting for a worker.
        var watch = Stopwatch.StartNew();
        var done = await GetTaskAsync(doneTaskId, HttpStatusCode.OK);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"Closed task read took {watch.Elapsed}.");
        Assert.Equal("Approve order", done.GetProperty("title").GetString());
        Assert.Equal($"draft:{doneName}", done.GetProperty("initialWork").GetString());
        Assert.Equal($"final:{doneName}", done.GetProperty("finalWork").GetString());
        Assert.Equal("approve", done.GetProperty("performedAction").GetString());
        Assert.Equal("ship it", done.GetProperty("comment").GetString());
        Assert.True(done.GetProperty("isCompleted").GetBoolean());
        Assert.False(done.GetProperty("timedOut").GetBoolean());
        Assert.False(done.GetProperty("workerUnavailable").GetBoolean());
        Assert.Equal("retired-test", done.GetProperty("metadata").GetProperty("source").GetString());
        Assert.Contains(done.GetProperty("availableActions").EnumerateArray(), a => a.GetString() == "hold");

        // Closed task cannot be changed.
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsJsonAsync(
            $"{tasksPath}/actions?taskId={Uri.EscapeDataString(doneTaskId)}",
            new PerformActionRequest { Action = "reject" })).StatusCode);

        // Running task: read-only with its last draft, bounded by the worker timeout.
        watch.Restart();
        var open = await GetTaskAsync(openTaskId, HttpStatusCode.OK);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"Running task read took {watch.Elapsed}.");
        Assert.True(open.GetProperty("workerUnavailable").GetBoolean());
        Assert.Equal("Running", open.GetProperty("status").GetString());
        Assert.Equal($"wip:{openName}", open.GetProperty("finalWork").GetString());
        Assert.False(open.GetProperty("isCompleted").GetBoolean());

        // Actions on it fail with 503, not a silent 400.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await PostAsJsonAsync(
            $"{tasksPath}/actions?taskId={Uri.EscapeDataString(openTaskId)}",
            new PerformActionRequest { Action = "approve" })).StatusCode);

        // Unknown task: 404.
        await GetTaskAsync($"{tenantId}:{agentName}:Task Workflow:{activationName}--missing", HttpStatusCode.NotFound);

        await RemoveLibActivationAsync(tenantId, activationId);
        await RemoveLibDeploymentAsync(tenantId, agentName);
        await RemoveLibTemplateAsync(agentName);
    }

    private static async Task StartReviewAsync(UserMessageContext context)
    {
        var taskName = context.Message.Text?.Trim() ?? string.Empty;
        await XiansContext.Workflows.StartAsync<HitlReviewWorkflow>(new object[] { taskName, 0 }, uniqueKey: taskName);
        await context.ReplyAsync($"waiting:{taskName}");
    }

    private async Task<JsonElement> GetTaskAsync(string taskId, HttpStatusCode expected)
    {
        var tenantId = taskId[..taskId.IndexOf(':')];
        BindTenantContext(tenantId, _adminUserId!);
        var response = await GetAsync($"/api/v1/admin/tenants/{tenantId}/tasks/by-id?taskId={Uri.EscapeDataString(taskId)}");
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(expected == response.StatusCode, $"Expected {expected}, got {response.StatusCode}: {body}");
        using var json = JsonDocument.Parse(body);
        return json.RootElement.Clone();
    }

    private async Task WaitForTaskAsync(string taskId, Func<JsonElement, bool> matches)
    {
        var tenantId = taskId[..taskId.IndexOf(':')];
        BindTenantContext(tenantId, _adminUserId!);
        var uri = $"/api/v1/admin/tenants/{tenantId}/tasks/by-id?taskId={Uri.EscapeDataString(taskId)}";
        var lastBody = string.Empty;
        for (var attempt = 0; attempt < 40; attempt++)
        {
            var response = await GetAsync(uri);
            lastBody = await response.Content.ReadAsStringAsync();
            if (response.StatusCode == HttpStatusCode.OK)
            {
                using var json = JsonDocument.Parse(lastBody);
                if (matches(json.RootElement))
                {
                    return;
                }
            }

            await Task.Delay(250);
        }

        Assert.Fail($"Task {taskId} did not reach the expected state. Last: {lastBody}");
    }
}
