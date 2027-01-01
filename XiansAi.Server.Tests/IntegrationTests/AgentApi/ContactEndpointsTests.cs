using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using Shared.Data.Models;
using Shared.Repositories;
using Tests.TestUtils;
using Features.AgentApi.Endpoints;

namespace Tests.IntegrationTests.AgentApi;

/// <summary>
/// Smoke tests for <c>POST /api/agent/contacts/email</c>: input validation and the response shape.
/// Who gets the email is covered by <c>ContactServiceNotifyAllTests</c>, the quota by <c>TenantRateLimiterTests</c>.
/// </summary>
public class ContactEndpointsTests : IntegrationTestBase
{
    public ContactEndpointsTests(MongoDbFixture mongoFixture) : base(mongoFixture)
    {
    }

    [Theory]
    [InlineData("", "body")]
    [InlineData("subject", "")]
    public async Task SendEmail_WithMissingSubjectOrBody_ReturnsBadRequest(string subject, string body)
    {
        var response = await _client.PostAsJsonAsync("/api/agent/contacts/email", new ContactEmailRequest(subject, body));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task SendEmail_ReturnsRecipientCount()
    {
        var response = await _client.PostAsJsonAsync("/api/agent/contacts/email",
            new ContactEmailRequest("[Xians] Test", "Hello from the contact email endpoint test."));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(json.TryGetProperty("recipients", out var recipients));
        Assert.True(recipients.GetInt32() >= 0);
    }

    [Fact]
    public async Task SendEmail_TenantWithContact_EmailsIt()
    {
        using (var scope = _factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IContactRepository>().CreateAsync(new Contact
            {
                Id = ObjectId.GenerateNewId().ToString(),
                TenantId = TestTenantId,
                Name = "Alex Admin",
                Email = $"alex-{Guid.NewGuid():N}@acme.test",
                CreatedBy = "test",
            });
        }

        var response = await _client.PostAsJsonAsync("/api/agent/contacts/email",
            new ContactEmailRequest("[Xians] Test", "Hello from the contact email endpoint test."));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(json.GetProperty("recipients").GetInt32() >= 1);
    }
}
