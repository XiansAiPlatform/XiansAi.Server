using System.Text.Json;
using Tests.TestUtils;
using Xians.Lib.Agents.Core;
using Xians.Lib.Agents.Documents;
using Xians.Lib.Agents.Documents.Models;
using Xians.Lib.Agents.Messaging;
using Xunit;

namespace Tests.IntegrationTests.AdminApi;

/// <summary>
/// Document Query filtered on a string metadata tag. Save and unfiltered Query stay on the
/// other Document DB cycles. A tag such as agentMemoryScope must match the stored string.
/// See https://xiansaiplatform.github.io/XiansAi.Docs/concepts/document-db/
/// </summary>
[Collection(AdminApiTemporalCollection.Name)]
public class AdminApiTemporalDocumentDbMetadataAgentLifecycleTests : AdminApiTemporalIntegrationTestBase
{
    public AdminApiTemporalDocumentDbMetadataAgentLifecycleTests(
        MongoDbFixture mongoDbFixture,
        TemporalFixture temporalFixture)
        : base(mongoDbFixture, temporalFixture)
    {
    }

    [Fact]
    public async Task DocumentDbMetadataAgent_QueryByStringMetadata_ReturnsMatchingScope()
    {
        var tenantId = $"test-tenant-{Guid.NewGuid()}";
        await ConfigureAdminApiClientAsync(tenantId);
        await CreateTestTenantAsync(tenantId);
        BindTenantContext(tenantId, _adminUserId!);

        var agentName = $"DocMeta {Guid.NewGuid():N}";
        const string activationName = "front-desk";

        await using var host = await LibAgentWorkflowHost.StartAsync(
            _factory.Server,
            Temporal.TargetHost,
            Temporal.Namespace,
            tenantId,
            _adminUserId!);

        var agent = RegisterDocumentMetadataAgent(host, agentName);
        await host.StartWorkersAsync(agent);
        await WaitForTemplateAsync(agentName);
        await DeployLibTemplateAsync(tenantId, agentName);
        var activationId = await ActivateLibAgentAsync(tenantId, agentName, activationName);

        await AssertAgentRepliesWithAsync(
            tenantId, agentName, activationName,
            "run:2:user:user-memory:shared:shared-memory:other:0",
            userText: "run");

        await RemoveLibActivationAsync(tenantId, activationId);
        await RemoveLibDeploymentAsync(tenantId, agentName);
        await RemoveLibTemplateAsync(agentName);
    }

    private static XiansAgent RegisterDocumentMetadataAgent(LibAgentWorkflowHost host, string agentName)
    {
        var agent = host.RegisterTemplate(agentName, "Document DB query by string metadata");
        var supervisor = agent.Workflows.DefineSupervisor();
        supervisor.OnUserChatMessage(HandleDocumentMetadataChatAsync);
        return agent;
    }

    private static async Task HandleDocumentMetadataChatAsync(UserMessageContext context)
    {
        try
        {
            await context.ReplyAsync(await DispatchAsync(context.Message.Text));
        }
        catch (Exception ex)
        {
            await context.ReplyAsync($"error:{ex.GetType().Name}:{ex.Message}");
        }
    }

    private static async Task<string> DispatchAsync(string? text)
    {
        if ((text ?? string.Empty).Trim() != "run")
        {
            return "unknown";
        }

        var documents = XiansContext.CurrentAgent.Documents;
        const string type = "memory";

        await documents.SaveAsync(Memory(type, "user-memory", "user"));
        await documents.SaveAsync(Memory(type, "shared-memory", "shared"));

        var all = await documents.QueryAsync(new DocumentQuery { Type = type, Limit = 10 });
        var user = await QueryScopeAsync(documents, type, "user");
        var shared = await QueryScopeAsync(documents, type, "shared");
        var other = await QueryScopeAsync(documents, type, "missing");

        return $"run:{all.Count}:user:{KeysOf(user)}:shared:{KeysOf(shared)}:other:{other.Count}";
    }

    private static Document Memory(string type, string key, string scope)
    {
        return new Document
        {
            Type = type,
            Key = key,
            Content = JsonSerializer.SerializeToElement(new { note = scope }),
            Metadata = new Dictionary<string, object> { ["agentMemoryScope"] = scope }
        };
    }

    private static Task<List<Document>> QueryScopeAsync(DocumentCollection documents, string type, string scope)
    {
        return documents.QueryAsync(new DocumentQuery
        {
            Type = type,
            Limit = 10,
            MetadataFilters = new Dictionary<string, object> { ["agentMemoryScope"] = scope }
        });
    }

    private static string KeysOf(IEnumerable<Document> documents)
    {
        return string.Join(
            ",",
            documents.Select(document => document.Key ?? "missing").OrderBy(key => key, StringComparer.Ordinal));
    }
}
