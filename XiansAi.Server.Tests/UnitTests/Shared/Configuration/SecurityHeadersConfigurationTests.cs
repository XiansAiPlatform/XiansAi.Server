using Features.Shared.Configuration;
using Xunit;

namespace XiansAi.Server.Tests.UnitTests.Shared.Configuration;

public class SecurityHeadersConfigurationTests
{
    private static Dictionary<string, string> ParseDirectives(string policy) =>
        policy.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(d => d.Split(' ', 2))
            .ToDictionary(p => p[0], p => p.Length > 1 ? p[1] : string.Empty);

    [Fact]
    public void ProductionCsp_DoesNotAllowInlineScriptsStylesOrEval()
    {
        var policy = SecurityHeadersConfiguration.BuildProductionCspPolicy();

        Assert.DoesNotContain("'unsafe-inline'", policy);
        Assert.DoesNotContain("'unsafe-eval'", policy);
    }

    [Fact]
    public void ProductionCsp_DoesNotAllowSchemeWideSources()
    {
        var directives = ParseDirectives(SecurityHeadersConfiguration.BuildProductionCspPolicy());

        foreach (var (name, value) in directives)
        {
            var sources = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            Assert.DoesNotContain("https:", sources);
            Assert.DoesNotContain("http:", sources);
            Assert.DoesNotContain("wss:", sources);
            Assert.DoesNotContain("ws:", sources);
            Assert.DoesNotContain("*", sources);
        }
    }

    [Theory]
    [InlineData("default-src", "'self'")]
    [InlineData("script-src", "'self'")]
    [InlineData("style-src", "'self'")]
    [InlineData("img-src", "'self' data:")]
    [InlineData("connect-src", "'self'")]
    [InlineData("frame-ancestors", "'none'")]
    [InlineData("form-action", "'self'")]
    [InlineData("object-src", "'none'")]
    [InlineData("base-uri", "'self'")]
    public void ProductionCsp_DefinesDirectiveExplicitly(string directive, string expected)
    {
        var directives = ParseDirectives(SecurityHeadersConfiguration.BuildProductionCspPolicy());

        Assert.True(directives.TryGetValue(directive, out var value), $"Missing {directive}");
        Assert.Equal(expected, value);
    }
}
