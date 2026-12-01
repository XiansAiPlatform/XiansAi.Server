using Features.AdminApi.Auth;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Shared.Auth;
using Shared.Data;
using Shared.Data.Models;
using Shared.Repositories;
using Tests.TestUtils;
using Xunit;

namespace Tests.IntegrationTests.AdminApi;

/// <summary>
/// End-to-end checks for #179: the share routes, share visits on messaging, and the opt-in deny
/// filter, against a real MongoDB.
/// </summary>
public class AdminActivationShareEndpointsTests : AdminApiIntegrationTestBase
{
    private const string Visitor = "visitor@example.com";

    public AdminActivationShareEndpointsTests(MongoDbFixture mongoDbFixture) : base(mongoDbFixture)
    {
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string uri, object? body = null, IDictionary<string, string>? headers = null)
    {
        using var request = new HttpRequestMessage(method, uri);
        if (body != null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }
        return await _client.SendAsync(request);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    private static string ShareRoute(string tenantId, string activationId) =>
        $"/api/v1/admin/tenants/{tenantId}/agentActivations/{activationId}/share";

    private async Task<(string TenantId, AgentActivation Activation, Agent Agent)> SetUpAsync(bool active = true, string name = "support")
    {
        var tenantId = $"test-tenant-{Guid.NewGuid()}";
        await ConfigureAdminApiClientAsync(tenantId);
        await CreateTestTenantAsync(tenantId);
        var agent = await CreateTestAgentAsync($"agent-{Guid.NewGuid()}", tenantId);
        await CreateBuiltInFlowDefinitionAsync(agent.Name, tenantId);
        var activation = await CreateTestActivationAsync(agent.Name, tenantId, isActive: active, name: name);
        return (tenantId, activation, agent);
    }

    private async Task<string> EnableAsync(string tenantId, string activationId)
    {
        var response = await SendAsync(HttpMethod.Put, ShareRoute(tenantId, activationId),
            new { audience = ActivationShareAudience.SignedIn, domains = Array.Empty<string>(), enabled = true });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await JsonAsync(response)).GetProperty("secret").GetString()!;
    }

    private Task<HttpResponseMessage> ResolveAsync(string secret, string visitor = Visitor) =>
        SendAsync(HttpMethod.Post, "/api/v1/admin/shares/resolve", new { secret, visitor });

    [Fact]
    public async Task Share_SaveGetResolve_ReturnsTenantAndActivation()
    {
        var (tenantId, activation, _) = await SetUpAsync();
        var secret = await EnableAsync(tenantId, activation.Id);

        var get = await JsonAsync(await SendAsync(HttpMethod.Get, ShareRoute(tenantId, activation.Id)));
        Assert.True(get.GetProperty("enabled").GetBoolean());
        Assert.Equal(secret, get.GetProperty("secret").GetString());

        var resolved = await ResolveAsync(secret);
        Assert.Equal(HttpStatusCode.OK, resolved.StatusCode);
        var body = await JsonAsync(resolved);
        Assert.Equal(tenantId, body.GetProperty("tenantId").GetString());
        Assert.Equal(activation.AgentName, body.GetProperty("agentName").GetString());
        Assert.Equal("support", body.GetProperty("activationName").GetString());
        Assert.True(body.GetProperty("active").GetBoolean());
    }

    [Fact]
    public async Task Share_StoresOnlyHashAndCiphertext()
    {
        var (tenantId, activation, _) = await SetUpAsync();
        var secret = await EnableAsync(tenantId, activation.Id);

        using var scope = _factory.Services.CreateScope();
        var db = await scope.ServiceProvider.GetRequiredService<IDatabaseService>().GetDatabaseAsync();
        var raw = await db.GetCollection<MongoDB.Bson.BsonDocument>("activations")
            .Find(Builders<MongoDB.Bson.BsonDocument>.Filter.Eq("_id", MongoDB.Bson.ObjectId.Parse(activation.Id)))
            .FirstAsync();

        Assert.DoesNotContain(secret, raw.ToJson());
        Assert.True(raw["share"].AsBsonDocument.Contains("secret_hash"));
    }

    [Fact]
    public async Task Reset_RetiresOldSecret()
    {
        var (tenantId, activation, _) = await SetUpAsync();
        var oldSecret = await EnableAsync(tenantId, activation.Id);

        var reset = await SendAsync(HttpMethod.Post, ShareRoute(tenantId, activation.Id) + "/reset");
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        var newSecret = (await JsonAsync(reset)).GetProperty("secret").GetString()!;

        Assert.Equal(HttpStatusCode.Forbidden, (await ResolveAsync(oldSecret)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ResolveAsync(newSecret)).StatusCode);
    }

    [Fact]
    public async Task Resolve_UnknownSecret_IsDeniedWithoutTenantData()
    {
        await SetUpAsync();

        var response = await ResolveAsync("not-a-real-secret");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.DoesNotContain("tenantId", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Write_ForActivationInAnotherTenant_IsRejected()
    {
        var (_, activation, _) = await SetUpAsync();
        var otherTenant = $"test-tenant-{Guid.NewGuid()}";
        await CreateTestTenantAsync(otherTenant);

        var response = await SendAsync(HttpMethod.Put, ShareRoute(otherTenant, activation.Id),
            new { audience = ActivationShareAudience.SignedIn, enabled = true });

        // The test key is a SysAdmin key, so the route tenant is accepted and the service's own tenant check answers.
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, ShareRoute(otherTenant, activation.Id))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Post, ShareRoute(otherTenant, activation.Id) + "/reset")).StatusCode);
    }

    [Fact]
    public async Task ShareVisit_History_AdmitsVisitorAndDeniesOtherParticipant()
    {
        var (tenantId, activation, _) = await SetUpAsync();
        var secret = await EnableAsync(tenantId, activation.Id);
        await SeedConversationAsync(tenantId, activation.AgentName, activation.Name, Visitor, "visitor message");
        var headers = new Dictionary<string, string> { ["X-Share-Secret"] = secret, ["X-On-Behalf-Of"] = Visitor };
        string History(string participant) =>
            $"/api/v1/admin/tenants/{tenantId}/messaging/history?agentName={activation.AgentName}&activationName={activation.Name}&participantId={Uri.EscapeDataString(participant)}";

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, History(Visitor), headers: headers)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, History("other@example.com"), headers: headers)).StatusCode);
    }

    [Fact]
    public async Task ShareVisit_ForInactiveActivation_IsDenied()
    {
        var (tenantId, activation, _) = await SetUpAsync(active: false);
        var secret = await EnableAsync(tenantId, activation.Id);
        var headers = new Dictionary<string, string> { ["X-Share-Secret"] = secret, ["X-On-Behalf-Of"] = Visitor };

        var response = await SendAsync(HttpMethod.Get,
            $"/api/v1/admin/tenants/{tenantId}/messaging/topics?agentName={activation.AgentName}&activationName={activation.Name}&participantId={Uri.EscapeDataString(Visitor)}",
            headers: headers);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task ShareVisit_DeleteOfAnotherParticipantsTopic_DeletesNothing()
    {
        var (tenantId, activation, _) = await SetUpAsync();
        var secret = await EnableAsync(tenantId, activation.Id);
        var seeded = await SeedConversationAsync(tenantId, activation.AgentName, activation.Name, "owner@example.com", "owner message", topic: "t1");
        var headers = new Dictionary<string, string> { ["X-Share-Secret"] = secret, ["X-On-Behalf-Of"] = Visitor };

        var response = await SendAsync(HttpMethod.Delete,
            $"/api/v1/admin/tenants/{tenantId}/messaging/messages?agentName={activation.AgentName}&activationName={activation.Name}&participantId=owner%40example.com&topic=t1",
            headers: headers);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var scope = _factory.Services.CreateScope();
        var db = await scope.ServiceProvider.GetRequiredService<IDatabaseService>().GetDatabaseAsync();
        var remaining = await db.GetCollection<ConversationMessage>("conversation_message")
            .CountDocumentsAsync(m => m.Id == seeded.Message.Id);
        Assert.Equal(1, remaining);
    }

    [Fact]
    public async Task OptIn_DeniesNonMember_AndExistingClientsAreUnchanged()
    {
        var (tenantId, _, _) = await SetUpAsync();
        var uri = $"/api/v1/admin/tenants/{tenantId}/agentActivations";
        var label = new Dictionary<string, string> { ["X-On-Behalf-Of"] = "not-a-member@example.com" };
        var optedIn = new Dictionary<string, string>(label) { ["X-Enforce-On-Behalf-Of"] = "true" };

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, uri, headers: label)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, uri, headers: optedIn)).StatusCode);
    }

    [Fact]
    public async Task OptIn_AllowsTenantMember()
    {
        var (tenantId, _, _) = await SetUpAsync();
        var member = $"member-{Guid.NewGuid()}";
        await CreateTestUserWithRoleAsync(member, tenantId, SystemRoles.TenantUser);
        var headers = new Dictionary<string, string> { ["X-On-Behalf-Of"] = member, ["X-Enforce-On-Behalf-Of"] = "true" };

        var response = await SendAsync(HttpMethod.Get, $"/api/v1/admin/tenants/{tenantId}/agentActivations", headers: headers);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private string Messaging(string tenantId, string path, AgentActivation activation, string participant = Visitor) =>
        $"/api/v1/admin/tenants/{tenantId}/messaging/{path}?agentName={Uri.EscapeDataString(activation.AgentName)}&activationName={activation.Name}&participantId={Uri.EscapeDataString(participant)}";

    private static Dictionary<string, string> Visit(string secret) =>
        new() { ["X-Share-Secret"] = secret, ["X-On-Behalf-Of"] = Visitor };

    private async Task<long> CountAsync<T>(string collection, FilterDefinition<T> filter)
    {
        using var scope = _factory.Services.CreateScope();
        var db = await scope.ServiceProvider.GetRequiredService<IDatabaseService>().GetDatabaseAsync();
        return await db.GetCollection<T>(collection).CountDocumentsAsync(filter);
    }

    [Fact]
    public async Task ShareVisit_DeleteOfOwnTopic_DeletesOnlyTheVisitorsMessages()
    {
        var (tenantId, activation, _) = await SetUpAsync();
        var secret = await EnableAsync(tenantId, activation.Id);
        var mine = await SeedConversationAsync(tenantId, activation.AgentName, activation.Name, Visitor, "mine", topic: "t1");
        var theirs = await SeedConversationAsync(tenantId, activation.AgentName, activation.Name, "owner@example.com", "theirs", topic: "t1");

        var response = await SendAsync(HttpMethod.Delete, Messaging(tenantId, "messages", activation) + "&topic=t1", headers: Visit(secret));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, await CountAsync("conversation_message", Builders<ConversationMessage>.Filter.Eq(m => m.Id, mine.Message.Id)));
        Assert.Equal(1, await CountAsync("conversation_message", Builders<ConversationMessage>.Filter.Eq(m => m.Id, theirs.Message.Id)));
    }

    [Fact]
    public async Task ShareVisit_SecretOfAnotherActivation_IsDenied()
    {
        var (tenantId, shared, agent) = await SetUpAsync();
        var secret = await EnableAsync(tenantId, shared.Id);
        var other = await CreateTestActivationAsync(agent.Name, tenantId, isActive: true, name: "other");

        var response = await SendAsync(HttpMethod.Get, Messaging(tenantId, "history", other), headers: Visit(secret));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task ShareVisit_DeniedSendAndListen_CreateNoThread()
    {
        var (tenantId, activation, _) = await SetUpAsync();
        var secret = await EnableAsync(tenantId, activation.Id);
        var stranger = "stranger@example.com";
        var send = await SendAsync(HttpMethod.Post, $"/api/v1/admin/tenants/{tenantId}/messaging/send",
            new { agentName = activation.AgentName, activationName = activation.Name, participantId = stranger, text = "hi", type = 0 },
            headers: Visit(secret));
        var listen = await SendAsync(HttpMethod.Get, Messaging(tenantId, "listen", activation, stranger), headers: Visit(secret));

        Assert.Equal(HttpStatusCode.Forbidden, send.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, listen.StatusCode);
        Assert.Equal(0, await CountAsync("conversation_thread", Builders<ConversationThread>.Filter.Eq(t => t.TenantId, tenantId)));
    }

    [Theory]
    [InlineData("read")]
    [InlineData("deleteActivation")]
    public async Task ShareVisit_RoutesOutsideAVisit_AreDenied(string route)
    {
        var (tenantId, activation, _) = await SetUpAsync();
        var secret = await EnableAsync(tenantId, activation.Id);
        var seeded = await SeedConversationAsync(tenantId, activation.AgentName, activation.Name, "owner@example.com", "owner message");
        var query = $"?agentName={Uri.EscapeDataString(activation.AgentName)}&activationName={activation.Name}&participantId={Uri.EscapeDataString(Visitor)}";

        var response = route == "read"
            ? await SendAsync(HttpMethod.Post, $"/api/v1/admin/tenants/{tenantId}/messaging/threads/{seeded.ThreadId}/read{query}", headers: Visit(secret))
            // The handler reads this segment as the activation name, so the seeded message would go without the filter.
            : await SendAsync(HttpMethod.Delete, $"/api/v1/admin/tenants/{tenantId}/messaging/agents/{Uri.EscapeDataString(activation.AgentName)}/activation/{activation.Name}{query}", headers: Visit(secret));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(1, await CountAsync("conversation_message", Builders<ConversationMessage>.Filter.Eq(m => m.Id, seeded.Message.Id)));
    }

    [Fact]
    public async Task ShareVisit_GrantsNoRoleOrAccess()
    {
        var (tenantId, activation, agent) = await SetUpAsync();
        var secret = await EnableAsync(tenantId, activation.Id);

        await ResolveAsync(secret);
        await SendAsync(HttpMethod.Get, Messaging(tenantId, "history", activation), headers: Visit(secret));

        Assert.Equal(0, await CountAsync("users", Builders<User>.Filter.Eq(u => u.Email, Visitor)));
        using var scope = _factory.Services.CreateScope();
        var stored = await scope.ServiceProvider.GetRequiredService<IAgentRepository>().GetByNameInternalAsync(agent.Name, tenantId);
        Assert.DoesNotContain(Visitor, stored!.OwnerAccess.Concat(stored.WriteAccess).Concat(stored.ReadAccess));
    }

    [Fact]
    public async Task Resolve_ForSomeoneOtherThanOnBehalfOf_IsDenied()
    {
        var (tenantId, activation, _) = await SetUpAsync();
        var secret = await EnableAsync(tenantId, activation.Id);
        var member = $"member-{Guid.NewGuid()}";
        await CreateTestUserWithRoleAsync(member, tenantId, SystemRoles.TenantUser);

        var response = await SendAsync(HttpMethod.Post, "/api/v1/admin/shares/resolve",
            new { secret, visitor = Visitor }, new Dictionary<string, string> { ["X-On-Behalf-Of"] = member });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Resolve_ForTheOnBehalfOfVisitor_InAnyCase_Succeeds()
    {
        var (tenantId, activation, _) = await SetUpAsync();
        var secret = await EnableAsync(tenantId, activation.Id);

        var response = await SendAsync(HttpMethod.Post, "/api/v1/admin/shares/resolve",
            new { secret, visitor = Visitor }, new Dictionary<string, string> { ["X-On-Behalf-Of"] = Visitor.ToUpperInvariant() });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public void ShareVisitEndpointNames_AreAllRegisteredMessagingRoutes()
    {
        var names = _factory.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>().Endpoints
            .OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText?.Contains("/messaging") == true)
            .Select(e => e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.IEndpointNameMetadata>()?.EndpointName)
            .ToHashSet();

        foreach (var name in ShareSecretAdmissionFilter.ShareVisitEndpoints.Append(ShareSecretAdmissionFilter.FileDownloadEndpoint))
        {
            Assert.Contains(name, names);
        }
    }

    public static TheoryData<string> ManagementReads => new()
    {
        "knowledge",
        "agents/{agentName}/schedules",
        "agentDeployments",
        "agent-access",
        "agents/{agentId}/access",
        "agents/{agentId}/ownership",
        "agentActivations/{activationId}/health-checks",
        "agentActivations/{activationId}/share",
    };

    [Theory]
    [MemberData(nameof(ManagementReads))]
    public async Task OptIn_DeniesNonMemberOnEveryManagementGroup_AndExistingClientsAreUnchanged(string template)
    {
        var (tenantId, activation, agent) = await SetUpAsync();
        var path = template
            .Replace("{agentName}", Uri.EscapeDataString(agent.Name))
            .Replace("{agentId}", agent.Id)
            .Replace("{activationId}", activation.Id);
        var uri = $"/api/v1/admin/tenants/{tenantId}/{path}";
        var label = new Dictionary<string, string> { ["X-On-Behalf-Of"] = "not-a-member@example.com" };
        var optedIn = new Dictionary<string, string>(label) { ["X-Enforce-On-Behalf-Of"] = "true" };

        var unchanged = await SendAsync(HttpMethod.Get, uri, headers: label);
        var denied = await SendAsync(HttpMethod.Get, uri, headers: optedIn);

        Assert.NotEqual(HttpStatusCode.Forbidden, unchanged.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Contains("You do not have access to this tenant.", await denied.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task OptIn_DeniesNonMemberShareWrite()
    {
        var (tenantId, activation, _) = await SetUpAsync();
        var headers = new Dictionary<string, string> { ["X-On-Behalf-Of"] = "not-a-member@example.com", ["X-Enforce-On-Behalf-Of"] = "true" };

        var response = await SendAsync(HttpMethod.Put, ShareRoute(tenantId, activation.Id),
            new { audience = ActivationShareAudience.SignedIn, enabled = true }, headers);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var scope = _factory.Services.CreateScope();
        var stored = await scope.ServiceProvider.GetRequiredService<IActivationRepository>().GetByIdAsync(activation.Id);
        Assert.Null(stored!.Share);
    }
}
