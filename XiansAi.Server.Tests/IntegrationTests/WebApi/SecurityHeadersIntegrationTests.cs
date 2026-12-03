using Features.Shared.Configuration;
using Microsoft.AspNetCore.Mvc.Testing;
using Tests.TestUtils;
using Xunit;

namespace Tests.IntegrationTests.WebApi;

/// <summary>
/// Boots the real host (non-Development environment, so the production policy applies)
/// and checks the Content-Security-Policy header that responses actually carry.
/// </summary>
public class SecurityHeadersIntegrationTests : IntegrationTestBase
{
    public SecurityHeadersIntegrationTests(MongoDbFixture mongoFixture) : base(mongoFixture)
    {
    }

    [Theory]
    [InlineData("/health")]
    [InlineData("/api-docs/index.html")]
    public async Task Response_CarriesProductionCsp_WithoutSchemeWideSources(string path)
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("http://localhost"),
        });

        var response = await client.GetAsync(path);

        Assert.True(response.Headers.TryGetValues("Content-Security-Policy", out var values),
            $"No Content-Security-Policy header on {path} (status {(int)response.StatusCode})");
        var policy = Assert.Single(values);
        Assert.Equal(SecurityHeadersConfiguration.BuildProductionCspPolicy(), policy);
        Assert.DoesNotContain("https:", policy);
        Assert.DoesNotContain("wss:", policy);
        Assert.DoesNotContain("'unsafe-inline'", policy);
        Assert.DoesNotContain("'unsafe-eval'", policy);
    }
}
