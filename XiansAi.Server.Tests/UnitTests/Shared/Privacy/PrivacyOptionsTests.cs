using Features.Shared.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shared.Configuration;
using Shared.Repositories;
using Shared.Services.Privacy;
using Xunit;

namespace Tests.UnitTests.Shared.Privacy;

public class PrivacyOptionsTests
{
    private const string ValidKey = "0123456789abcdef0123456789abcdef";

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(v => $"Privacy:{v.Key}", v => (string?)v.Value))
            .Build();

    [Fact]
    public void Defaults_AreOffWithSevenDayWindow()
    {
        var options = PrivacyOptions.FromConfiguration(Config());

        Assert.False(options.Enabled);
        Assert.Equal(TimeSpan.FromDays(7), options.ErasureDelay);
        Assert.Equal(60, options.PollIntervalSeconds);
        Assert.Equal(10, options.MaxAttempts);
        Assert.Null(options.PseudonymKey);
        Assert.Equal(TimeSpan.FromMinutes(30), options.LeaseDuration);
        Assert.Equal(5, options.BatchSize);
        Assert.Equal(TimeSpan.FromMinutes(1), options.RetryBaseDelay);
        Assert.Equal(TimeSpan.FromHours(1), options.RetryMaxDelay);
        Assert.Null(options.PrivacyNoticeUrl);
    }

    [Fact]
    public void PrivacyNoticeUrl_IsReadAndTrimmed()
    {
        var options = PrivacyOptions.FromConfiguration(Config(("PrivacyNoticeUrl", "  https://example.com/privacy ")));

        Assert.Equal("https://example.com/privacy", options.PrivacyNoticeUrl);
    }

    [Fact]
    public void PrivacyNoticeUrl_Blank_IsTreatedAsNotSet()
    {
        Assert.Null(PrivacyOptions.FromConfiguration(Config(("PrivacyNoticeUrl", "   "))).PrivacyNoticeUrl);
    }

    [Theory]
    [InlineData("https://example.com/privacy")]
    [InlineData("http://intranet.local/privacy")]
    public void PrivacyNoticeUrl_HttpOrHttps_IsValid(string url)
    {
        new PrivacyOptions { Enabled = true, PseudonymKey = ValidKey, PrivacyNoticeUrl = url }.Validate();
    }

    [Theory]
    [InlineData("example.com/privacy")]
    [InlineData("/privacy")]
    [InlineData("ftp://example.com/privacy")]
    [InlineData("javascript:alert(1)")]
    public void PrivacyNoticeUrl_NotAnAbsoluteHttpUrl_Throws(string url)
    {
        var options = new PrivacyOptions { Enabled = true, PseudonymKey = ValidKey, PrivacyNoticeUrl = url };

        var exception = Assert.Throws<InvalidOperationException>(options.Validate);
        Assert.Contains("PrivacyNoticeUrl", exception.Message);
    }

    [Fact]
    public void WorkerSettings_AreRead()
    {
        var options = PrivacyOptions.FromConfiguration(Config(
            ("LeaseDuration", "45m"), ("BatchSize", "10"), ("RetryBaseDelay", "30s"), ("RetryMaxDelay", "2h")));

        Assert.Equal(TimeSpan.FromMinutes(45), options.LeaseDuration);
        Assert.Equal(10, options.BatchSize);
        Assert.Equal(TimeSpan.FromSeconds(30), options.RetryBaseDelay);
        Assert.Equal(TimeSpan.FromHours(2), options.RetryMaxDelay);
    }

    [Theory]
    [InlineData("LeaseDuration")]
    [InlineData("RetryBaseDelay")]
    [InlineData("RetryMaxDelay")]
    public void InvalidWorkerDuration_WhenEnabled_Throws(string setting)
    {
        Assert.Throws<InvalidOperationException>(() =>
            PrivacyOptions.FromConfiguration(Config(("Enabled", "true"), (setting, "soon"))));
    }

    [Fact]
    public void ErasureDelay_UsesServerDurationFormat()
    {
        var options = PrivacyOptions.FromConfiguration(Config(("ErasureDelay", "2d 12h")));

        Assert.Equal(TimeSpan.FromHours(60), options.ErasureDelay);
    }

    [Fact]
    public void InvalidErasureDelay_WhenEnabled_Throws()
    {
        Assert.Throws<InvalidOperationException>(() =>
            PrivacyOptions.FromConfiguration(Config(("Enabled", "true"), ("ErasureDelay", "seven days"))));
    }

    [Fact]
    public void InvalidErasureDelay_WhenDisabled_DoesNotBlockStartup()
    {
        var services = new ServiceCollection().AddPrivacyServices(Config(("ErasureDelay", "seven days")));

        Assert.Contains(services, d => d.ServiceType == typeof(PrivacyOptions));
    }

    [Theory]
    [InlineData("PollIntervalSeconds")]
    [InlineData("MaxAttempts")]
    [InlineData("BatchSize")]
    public void InvalidNumber_WhenDisabled_DoesNotBlockStartup(string setting)
    {
        var services = new ServiceCollection().AddPrivacyServices(Config((setting, "sixty")));

        Assert.Contains(services, d => d.ServiceType == typeof(PrivacyOptions));
    }

    [Theory]
    [InlineData("PollIntervalSeconds")]
    [InlineData("MaxAttempts")]
    [InlineData("BatchSize")]
    public void InvalidNumber_WhenEnabled_Throws(string setting)
    {
        Assert.Throws<InvalidOperationException>(() =>
            PrivacyOptions.FromConfiguration(Config(("Enabled", "true"), (setting, "sixty"))));
    }

    [Fact]
    public void Disabled_DoesNotRequireKey()
    {
        PrivacyOptions.FromConfiguration(Config()).Validate();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("too-short")]
    public void Enabled_WithoutValidKey_Throws(string? key)
    {
        var values = key == null
            ? new[] { ("Enabled", "true") }
            : new[] { ("Enabled", "true"), ("PseudonymKey", key) };

        var options = PrivacyOptions.FromConfiguration(Config(values));

        Assert.Throws<InvalidOperationException>(options.Validate);
    }

    public static TheoryData<PrivacyOptions> OutOfRangeOptions() =>
    [
        new PrivacyOptions { Enabled = true, PseudonymKey = ValidKey, ErasureDelay = TimeSpan.FromHours(-1) },
        new PrivacyOptions { Enabled = true, PseudonymKey = ValidKey, PollIntervalSeconds = 0 },
        new PrivacyOptions { Enabled = true, PseudonymKey = ValidKey, MaxAttempts = 0 },
        new PrivacyOptions { Enabled = true, PseudonymKey = ValidKey, LeaseDuration = TimeSpan.FromSeconds(30) },
        new PrivacyOptions { Enabled = true, PseudonymKey = ValidKey, BatchSize = 0 },
        new PrivacyOptions { Enabled = true, PseudonymKey = ValidKey, BatchSize = 101 },
        new PrivacyOptions { Enabled = true, PseudonymKey = ValidKey, RetryBaseDelay = TimeSpan.Zero },
        new PrivacyOptions
        {
            Enabled = true, PseudonymKey = ValidKey, RetryBaseDelay = TimeSpan.FromMinutes(10), RetryMaxDelay = TimeSpan.FromMinutes(5)
        }
    ];

    [Theory]
    [MemberData(nameof(OutOfRangeOptions))]
    public void Enabled_WithOutOfRangeValue_Throws(PrivacyOptions options)
    {
        Assert.Throws<InvalidOperationException>(options.Validate);
    }

    [Fact]
    public void Enabled_WithZeroErasureDelay_Passes()
    {
        new PrivacyOptions { Enabled = true, PseudonymKey = ValidKey, ErasureDelay = TimeSpan.Zero }.Validate();
    }

    [Fact]
    public void Enabled_WithValidKey_Passes()
    {
        PrivacyOptions.FromConfiguration(Config(("Enabled", "true"), ("PseudonymKey", ValidKey))).Validate();
    }

    [Fact]
    public void AddPrivacyServices_WhenDisabled_RegistersOnlyOptions()
    {
        var services = new ServiceCollection().AddPrivacyServices(Config());

        Assert.Contains(services, d => d.ServiceType == typeof(PrivacyOptions));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IPrivacyRequestRepository));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IPrivacySubjectResolver));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IPseudonymiser));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IPrivacySubjectHasher));
        Assert.DoesNotContain(services, d => d.ImplementationType == typeof(PrivacyRequestWorker)); // no worker runs
    }

    [Fact]
    public void AddPrivacyServices_WhenEnabled_RegistersFoundation()
    {
        var services = new ServiceCollection()
            .AddPrivacyServices(Config(("Enabled", "true"), ("PseudonymKey", ValidKey)));

        Assert.Contains(services, d => d.ServiceType == typeof(IPrivacyRequestRepository));
        Assert.Contains(services, d => d.ServiceType == typeof(IPrivacySubjectResolver));
        Assert.Contains(services, d => d.ServiceType == typeof(IPseudonymiser));
        Assert.Contains(services, d => d.ServiceType == typeof(IPrivacySubjectHasher));
        Assert.Contains(services, d => d.ServiceType == typeof(IPrivacyAccessResolver));
        Assert.Contains(services, d => d.ServiceType == typeof(IPrivacyRequestService));
        Assert.Contains(services, d => d.ServiceType == typeof(IPrivacyOpenRequestGuard));
        Assert.Contains(services, d => d.ServiceType == typeof(IPrivacyErasureProcessor));
        Assert.Contains(services, d => d.ImplementationType == typeof(PrivacyRequestWorker));
    }

    [Fact]
    public void AddPrivacyServices_WhenEnabledWithoutKey_FailsStartup()
    {
        Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddPrivacyServices(Config(("Enabled", "true"))));
    }
}
