using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using Shared.Data;
using Shared.Repositories;
using Tests.TestUtils;

namespace Tests.IntegrationTests.AgentApi;

/// <summary>
/// #639: agents store tool-call records and read them back with includeTypes; nobody else sees them.
/// </summary>
public class ToolCallHistoryTests : IntegrationTestBase, IClassFixture<MongoDbFixture>
{
    private const string HistoryPath = "/api/agent/conversation/history";
    private const string ToolCallPath = "/api/agent/conversation/outbound/tool-call";

    private WebApplicationFactory<Program>? _loggingHost;

    public ToolCallHistoryTests(MongoDbFixture mongoFixture) : base(mongoFixture)
    {
    }

    public override async Task DisposeAsync()
    {
        if (_loggingHost != null)
        {
            await _loggingHost.DisposeAsync();
        }
        await base.DisposeAsync();
    }

    // AC1: without includeTypes, each branch returns what it returned before #639.
    [Fact]
    public async Task History_WithoutIncludeTypes_KeepsTodaysResultAndHidesToolCalls()
    {
        var (workflowId, participantId) = NewConversation();
        var threadId = await SeedMixedThreadAsync(workflowId, participantId);

        var byWorkflow = await GetHistoryAsync($"workflowId={Esc(workflowId)}&participantId={Esc(participantId)}");
        Assert.Equal(["Reasoning", "Tool", "Chat"], byWorkflow.Select(m => m.Type));

        var byThread = await GetHistoryAsync($"workflowId={Esc(workflowId)}&participantId={Esc(participantId)}&threadId={threadId}");
        Assert.Equal(["Chat"], byThread.Select(m => m.Type));
    }

    // AC2, AC5: requested types come back together, newest first, each with its type and payload.
    [Fact]
    public async Task History_WithIncludeTypes_ReturnsExactlyThoseTypesInOrder()
    {
        var (workflowId, participantId) = NewConversation();
        var threadId = await SeedMixedThreadAsync(workflowId, participantId);

        foreach (var query in new[]
                 {
                     $"workflowId={Esc(workflowId)}&participantId={Esc(participantId)}&includeTypes=Chat,ToolCall",
                     $"workflowId={Esc(workflowId)}&participantId={Esc(participantId)}&threadId={threadId}&includeTypes=chat, toolcall"
                 })
        {
            var messages = await GetHistoryAsync(query);
            Assert.Equal(["ToolCall", "Chat"], messages.Select(m => m.Type));

            var toolCall = messages[0].Raw;
            Assert.Equal("call-1", toolCall.GetProperty("toolCallId").GetString());
            var data = toolCall.GetProperty("data");
            Assert.Equal("call-1", data.GetProperty("callId").GetString());
            Assert.Equal("create_bookings", data.GetProperty("toolName").GetString());
            Assert.Equal(["2026-12-01", "2026-12-02"],
                data.GetProperty("arguments").GetProperty("dates").EnumerateArray().Select(d => d.GetString()));
            Assert.Equal(2, data.GetProperty("result").GetProperty("count").GetInt32());
        }
    }

    // AC3
    [Fact]
    public async Task History_WithUnknownType_ReturnsBadRequestListingAcceptedTypes()
    {
        var (workflowId, participantId) = NewConversation();

        foreach (var types in new[] { "Chat,Bogus", "Heartbeat", "0" })
        {
            var response = await _client.GetAsync(
                $"{HistoryPath}?workflowId={Esc(workflowId)}&participantId={Esc(participantId)}&page=1&pageSize=10&includeTypes={types}");

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("Accepted types: Chat, Tool, Reasoning, ToolCall", await response.Content.ReadAsStringAsync());
        }
    }

    // Q9: pageSize counts every returned type.
    [Fact]
    public async Task History_PageSizeCountsAllRequestedTypes()
    {
        var (workflowId, participantId) = NewConversation();
        await SeedMixedThreadAsync(workflowId, participantId);

        var page = await GetHistoryAsync(
            $"workflowId={Esc(workflowId)}&participantId={Esc(participantId)}&includeTypes=Chat,Tool,Reasoning,ToolCall", pageSize: 2);

        Assert.Equal(["ToolCall", "Reasoning"], page.Select(m => m.Type));
    }

    // AC4, AC6: storing the same call id again replaces the record and keeps its place.
    [Fact]
    public async Task StoreToolCall_SameCallIdTwice_KeepsOneRecordWithLatestContent()
    {
        var (workflowId, participantId) = NewConversation();

        var first = await StoreToolCallAsync(workflowId, participantId, "call-9", "lookup", new { q = "a" }, result: null);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var stored = await FindToolCallsAsync(workflowId, participantId);
        var original = Assert.Single(stored);

        var second = await StoreToolCallAsync(workflowId, participantId, "call-9", "lookup", new { q = "a" }, new { hits = 3 });
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);

        var updated = Assert.Single(await FindToolCallsAsync(workflowId, participantId));
        Assert.Equal(original.Id, updated.Id);
        Assert.Equal(original.CreatedAt, updated.CreatedAt, TimeSpan.FromMilliseconds(1));
        Assert.Equal(TestTenantId, updated.TenantId);
        Assert.Equal(MessageDirection.Outgoing, updated.Direction);
        Assert.Equal(MessageStatus.Read, updated.Status);

        var history = await GetHistoryAsync($"workflowId={Esc(workflowId)}&participantId={Esc(participantId)}&includeTypes=ToolCall");
        var record = Assert.Single(history).Raw.GetProperty("data");
        Assert.Equal(3, record.GetProperty("result").GetProperty("hits").GetInt32());
    }

    // AC7
    [Theory]
    [InlineData(null, "lookup")]
    [InlineData("call-1", null)]
    [InlineData(" ", "lookup")]
    public async Task StoreToolCall_WithoutCallIdOrToolName_ReturnsBadRequestAndStoresNothing(string? callId, string? toolName)
    {
        var (workflowId, participantId) = NewConversation();

        var response = await StoreToolCallAsync(workflowId, participantId, callId, toolName, new { q = 1 }, null);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(await FindToolCallsAsync(workflowId, participantId));
    }

    // AC8
    [Fact]
    public async Task StoreToolCall_OverSizeCap_IsRejectedNamingTheCapAndStoresNothing()
    {
        var (workflowId, participantId) = NewConversation();
        var bigResult = new { text = new string('x', 65536) };

        var response = await StoreToolCallAsync(workflowId, participantId, "call-big", "fetch", new { }, bigResult);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Contains("Tool-call record exceeds 65536 bytes", await response.Content.ReadAsStringAsync());
        Assert.Empty(await FindToolCallsAsync(workflowId, participantId));
    }

    // AC9: readers other than an agent that asks for ToolCall never get one.
    [Fact]
    public async Task OtherReaders_NeverReturnToolCallRecords()
    {
        var (workflowId, participantId) = NewConversation();
        var threadId = await SeedMixedThreadAsync(workflowId, participantId);

        using var scope = _factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IConversationRepository>();

        // WebApi MessagingService and User REST thread reads use the repository default.
        var byThread = await repository.GetMessagesByThreadIdAsync(TestTenantId, threadId, 1, 50);
        Assert.DoesNotContain(byThread, m => m.MessageType == MessageType.ToolCall);
        Assert.Equal(3, byThread.Count);

        // User REST, ChatHub, TenantChatHub and Admin history (chatOnly=false) use the workflow + participant read.
        var tenantContext = scope.ServiceProvider.GetRequiredService<Shared.Auth.ITenantContext>();
        tenantContext.TenantId = TestTenantId;
        var byWorkflow = await repository.GetMessagesByWorkflowAndParticipantAsync(workflowId, participantId, 1, 50);
        Assert.DoesNotContain(byWorkflow, m => m.MessageType == MessageType.ToolCall);

        // Feedback context around the chat message.
        var chat = byThread.Single(m => m.MessageType == MessageType.Chat);
        var context = await repository.GetThreadContextAroundMessageAsync(TestTenantId, threadId, chat.Id, 10, 10);
        Assert.DoesNotContain(context, m => m.MessageType == MessageType.ToolCall);
    }

    // AC10: topics do not count tool-call records, and a topic holding only tool calls is not listed.
    [Fact]
    public async Task Topics_IgnoreToolCallRecords()
    {
        var (workflowId, participantId) = NewConversation();
        var threadId = await SeedMixedThreadAsync(workflowId, participantId);
        await StoreToolCallAsync(workflowId, participantId, "call-hidden-topic", "lookup", new { }, null, scope: "only-tool-calls");

        using var scope = _factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IConversationRepository>();

        var topics = await repository.GetTopicsByThreadIdAsync(TestTenantId, threadId, 1, 50);

        var defaultTopic = Assert.Single(topics.Topics);
        Assert.Null(defaultTopic.Scope);
        Assert.Equal(3, defaultTopic.MessageCount);
        // Only the outgoing chat is unread; the outgoing tool-call records are not counted.
        Assert.Equal(1, await repository.GetUnreadMessageCountAsync(TestTenantId, threadId));
        var unreadByTopic = Assert.Single(await repository.GetUnreadCountsByScopeAsync(TestTenantId, threadId));
        Assert.Null(unreadByTopic.Scope);
        Assert.Equal(1, unreadByTopic.UnreadCount);
    }

    // AC11: expiry comes from retention, and deleting the thread removes the records.
    [Fact]
    public async Task StoredRecord_ExpiresAfterRetention_AndIsDeletedWithItsThread()
    {
        var (workflowId, participantId) = NewConversation();
        var before = DateTime.UtcNow;

        await StoreToolCallAsync(workflowId, participantId, "call-ttl", "lookup", new { }, null);

        var record = Assert.Single(await FindToolCallsAsync(workflowId, participantId));
        Assert.NotNull(record.ExpiresAt);
        Assert.InRange(record.ExpiresAt!.Value, before.AddDays(180).AddMinutes(-1), DateTime.UtcNow.AddDays(180).AddMinutes(1));

        using var scope = _factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IConversationRepository>();
        await repository.DeleteMessagesByThreadIdAsync(record.ThreadId);

        Assert.Empty(await FindToolCallsAsync(workflowId, participantId));
    }

    // AC12: a record is stored under the caller's tenant and found only through it.
    [Fact]
    public async Task StoredRecord_IsScopedToTheCallersTenant()
    {
        var (workflowId, participantId) = NewConversation();
        await StoreToolCallAsync(workflowId, participantId, "call-tenant", "lookup", new { }, null);

        var record = Assert.Single(await FindToolCallsAsync(workflowId, participantId));
        Assert.Equal(TestTenantId, record.TenantId);

        using var scope = _factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IConversationRepository>();
        var otherTenant = await repository.GetMessagesByThreadIdAsync(
            "other-tenant", record.ThreadId, 1, 50, includeTypes: [MessageType.ToolCall]);
        Assert.Empty(otherTenant);
    }

    // AC12: the server logs ids and the tool name only, never the arguments or the result.
    [Fact]
    public async Task StoreAndRead_NeverLogArgumentsOrResult()
    {
        var logs = new CapturingLoggerProvider();
        _loggingHost = _factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<ILoggerProvider>(logs)));
        using var client = _loggingHost.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("http://localhost") });
        ConfigureClientWithAuth(client);

        var (workflowId, participantId) = NewConversation();
        var argumentMarker = $"arg-secret-{Guid.NewGuid():N}";
        var resultMarker = $"result-secret-{Guid.NewGuid():N}";

        var stored = await client.PostAsJsonAsync(ToolCallPath, new
        {
            workflowId, participantId, callId = "call-log", toolName = "lookup",
            arguments = new { q = argumentMarker }, result = new { a = resultMarker }
        });
        Assert.Equal(HttpStatusCode.OK, stored.StatusCode);

        var tooBig = await client.PostAsJsonAsync(ToolCallPath, new
        {
            workflowId, participantId, callId = "call-log-big", toolName = "lookup",
            arguments = new { q = argumentMarker }, result = new { a = resultMarker + new string('x', 70000) }
        });
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooBig.StatusCode);

        var history = await client.GetAsync(
            $"{HistoryPath}?workflowId={Esc(workflowId)}&participantId={Esc(participantId)}&page=1&pageSize=10&includeTypes=ToolCall");
        Assert.Contains(resultMarker, await history.Content.ReadAsStringAsync());

        Assert.Contains(logs.Entries, e => e.Message.Contains("call-log"));
        Assert.DoesNotContain(logs.Entries, e => e.Message.Contains(argumentMarker) || e.Message.Contains(resultMarker));
    }

    // Index: one record per call id per thread, enforced by the partial unique index.
    [Fact]
    public async Task ToolCallIndex_IsPartialAndUnique()
    {
        var indexes = await (await _database.GetCollection<BsonDocument>("conversation_message").Indexes.ListAsync()).ToListAsync();
        var index = indexes.Single(i => i["name"] == "thread_tool_call_lookup");

        Assert.True(index["unique"].AsBoolean);
        Assert.Equal(new BsonDocument("message_type", "ToolCall"), index["partialFilterExpression"].AsBsonDocument);
    }

    #region Helpers

    private sealed record HistoryMessage(string? Type, JsonElement Raw);

    private static (string WorkflowId, string ParticipantId) NewConversation() =>
        ($"{TestTenantId}:ToolAgent:Conversational:{Guid.NewGuid():N}", $"tool-user-{Guid.NewGuid():N}@example.com");

    private static string Esc(string value) => Uri.EscapeDataString(value);

    /// <summary>
    /// A thread holding, oldest first: Chat, Tool, Reasoning, ToolCall. Returns its thread id.
    /// </summary>
    private async Task<string> SeedMixedThreadAsync(string workflowId, string participantId)
    {
        var chat = await _client.PostAsJsonAsync("/api/agent/conversation/outbound/chat",
            new { workflowId, participantId, text = "I booked both days." });
        Assert.Equal(HttpStatusCode.OK, chat.StatusCode);
        var threadId = (await chat.Content.ReadFromJsonAsync<string>())!;

        foreach (var (path, text) in new[] { ("tool", "Booking..."), ("reasoning", "User wants two days") })
        {
            await Task.Delay(5);
            var response = await _client.PostAsJsonAsync($"/api/agent/conversation/outbound/{path}",
                new { workflowId, participantId, text });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        await Task.Delay(5);
        var toolCall = await StoreToolCallAsync(workflowId, participantId, "call-1", "create_bookings",
            new { dates = new[] { "2026-12-01", "2026-12-02" } }, new { count = 2 });
        Assert.Equal(HttpStatusCode.OK, toolCall.StatusCode);
        Assert.Equal(threadId, await toolCall.Content.ReadFromJsonAsync<string>());

        return threadId;
    }

    private async Task<HttpResponseMessage> StoreToolCallAsync(
        string workflowId, string participantId, string? callId, string? toolName, object arguments, object? result,
        string? scope = null)
    {
        return await _client.PostAsJsonAsync(ToolCallPath, new
        {
            workflowId,
            participantId,
            scope,
            callId,
            toolName,
            arguments,
            result
        });
    }

    private async Task<List<HistoryMessage>> GetHistoryAsync(string query, int pageSize = 50)
    {
        var response = await _client.GetAsync($"{HistoryPath}?{query}&page=1&pageSize={pageSize}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var messages = await response.Content.ReadFromJsonAsync<JsonElement>();
        return messages.EnumerateArray()
            .Select(m => new HistoryMessage(m.GetProperty("messageType").GetString(), m.Clone()))
            .ToList();
    }

    private async Task<List<ConversationMessage>> FindToolCallsAsync(string workflowId, string participantId)
    {
        var collection = _database.GetCollection<ConversationMessage>("conversation_message");
        return await collection.Find(m =>
                m.WorkflowId == workflowId
                && m.ParticipantId == participantId
                && m.MessageType == MessageType.ToolCall)
            .ToListAsync();
    }

    #endregion
}
