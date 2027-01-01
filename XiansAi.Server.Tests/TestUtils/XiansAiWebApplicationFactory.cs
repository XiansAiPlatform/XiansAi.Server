using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Moq;
using Shared.Data;
using Shared.Services;
using Shared.Services.HealthChecks;
using Microsoft.Extensions.Logging;
using System.IO;
using Shared.Utils.Services;
using Shared.Providers.Auth;
using Shared.Utils;
using Shared.Utils.Temporal;
using Shared.Data.Models;
using MongoDB.Bson;
using MongoDB.Driver;
using Shared.Auth;
using Temporalio.Client;

namespace Tests.TestUtils;

public class XiansAiWebApplicationFactory : WebApplicationFactory<Program>
{
    private readonly MongoDbFixture _mongoFixture;
    private const string TestTenantId = "test-tenant";
    private readonly string? _environment;
    private readonly TemporalFixture? _temporalFixture;

    public XiansAiWebApplicationFactory(
        MongoDbFixture mongoFixture,
        string? environment = null,
        TemporalFixture? temporalFixture = null)
    {
        _mongoFixture = mongoFixture;
        _environment = environment;
        _temporalFixture = temporalFixture;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(_environment ?? "Tests");

        // Set up test configuration
        builder.ConfigureAppConfiguration((context, config) =>
        {
            config.Sources.Clear();

            // Add the test configuration file. Resolve it from the test assembly's output
            // directory (where the csproj copies it) rather than the process working directory,
            // which varies depending on how the tests are launched.
            var testConfigPath = ResolveTestConfigPath();
            if (testConfigPath == null)
            {
                throw new FileNotFoundException(
                    "appsettings.Tests.json could not be located. Ensure it is copied to the test output directory.");
            }
            config.AddJsonFile(testConfigPath, optional: false, reloadOnChange: false);

            // Override the MongoDB connection string with the live test fixture's address.
            // EncryptionKeys:BaseSecret is intentionally NOT overridden here — it is sourced
            // from appsettings.Tests.json (a synthetic, non-sensitive fixture) and can be
            // replaced at runtime via the EncryptionKeys__BaseSecret environment variable
            // through the AddEnvironmentVariables() source registered below.
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MongoDB:ConnectionString"] = _mongoFixture.MongoConfig.ConnectionString,
                ["MongoDB:DatabaseName"] = _mongoFixture.MongoConfig.DatabaseName
            });

            // Register environment variables so devs can override any test fixture
            // (e.g. EncryptionKeys__BaseSecret, Certificates__AppServerCertPassword) without
            // editing the committed JSON. Standard ASP.NET Core double-underscore syntax.
            config.AddEnvironmentVariables();

            // Pin Temporal to the local CLI/dev server after env vars so leftover
            // Temporal__* values cannot redirect these tests at a remote cluster.
            if (_temporalFixture != null)
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Temporal:FlowServerUrl"] = _temporalFixture.TargetHost,
                    ["Temporal:FlowServerNamespace"] = _temporalFixture.Namespace
                });
            }
        });

        builder.ConfigureServices(services =>
        {
            // Override MongoDB services
            RemoveService<IMongoDbClientService>(services);
            services.AddSingleton<IMongoDbClientService>(_mongoFixture.MongoClientService);

            // Mock external services only
            var mockEmailService = new Mock<IEmailService>();
            mockEmailService.Setup(x => x.SendEmailAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()))
                .Returns(Task.CompletedTask);
            mockEmailService.Setup(x => x.SendToEachAsync(It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string? _, IReadOnlyCollection<string> to, string _, string _, CancellationToken _) => new EmailBatchResult(true, to.Count));
            RemoveService<IEmailService>(services);
            services.AddSingleton(mockEmailService.Object);

            // Mock background task service
            var mockBackgroundTaskService = new Mock<IBackgroundTaskService>();
            RemoveService<IBackgroundTaskService>(services);
            services.AddSingleton(mockBackgroundTaskService.Object);

            // Default tests mock Temporal. Opt-in Temporal tests keep the real gateway
            // and ActivationCleanupService so deactivate/schedule cleanup hit the local CLI.
            if (_temporalFixture == null)
            {
                var mockTemporalGatewayService = new Mock<ITemporalGatewayService>();
                mockTemporalGatewayService
                    .Setup(x => x.GetClientAsync(It.IsAny<string>(), It.IsAny<string?>()))
                    .ReturnsAsync(Mock.Of<ITemporalClient>());
                mockTemporalGatewayService
                    .Setup(x => x.GetClientsAsync(It.IsAny<string>()))
                    .Returns(EmptyTemporalClients());
                mockTemporalGatewayService
                    .Setup(x => x.RemoveClients(It.IsAny<string>()))
                    .Returns(Task.CompletedTask);
                RemoveService<ITemporalGatewayService>(services);
                services.AddSingleton(mockTemporalGatewayService.Object);

                var mockActivationCleanupService = new Mock<IActivationCleanupService>();
                mockActivationCleanupService
                    .Setup(x => x.CleanupActivationResourcesAsync(It.IsAny<AgentActivation>()))
                    .ReturnsAsync(ServiceResult<ActivationCleanupResult>.Success(new ActivationCleanupResult()));
                RemoveService<IActivationCleanupService>(services);
                services.AddSingleton(mockActivationCleanupService.Object);

                // Health checks: keep schedules in memory and don't start the worker,
                // so tests don't keep trying to connect to Temporal.
                RemoveService<IHealthCheckScheduler>(services);
                services.AddSingleton<FakeHealthCheckScheduler>();
                services.AddSingleton<IHealthCheckScheduler>(sp => sp.GetRequiredService<FakeHealthCheckScheduler>());
                var healthCheckWorker = services.FirstOrDefault(d =>
                    d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)
                    && d.ImplementationType == typeof(HealthCheckWorkerService));
                if (healthCheckWorker != null)
                {
                    services.Remove(healthCheckWorker);
                }
            }

            // Mock IUserTenantService to always return the test tenant for the test user
            var mockUserTenantService = new Mock<IUserTenantService>();
            // Authorize the test user for both tenants
            var authorizedTenants = new List<TenantInfoDto>
            {
                new TenantInfoDto { TenantId = TestTenantId, Name = "Test Tenant" },
                new TenantInfoDto { TenantId = "99x.io", Name = "99x" }
            };
            mockUserTenantService.Setup(x => x.GetTenantsForCurrentUser())
                .ReturnsAsync(ServiceResult<List<TenantInfoDto>>.Success(authorizedTenants));
            RemoveService<IUserTenantService>(services);
            services.AddSingleton<IUserTenantService>(mockUserTenantService.Object);

            // Mock CertificateGenerator to avoid certificate configuration issues
            RemoveService<CertificateGenerator>(services);
            services.AddSingleton<CertificateGenerator>(sp =>
            {
                var logger = sp.GetRequiredService<ILogger<CertificateGenerator>>();
                var env = sp.GetRequiredService<IWebHostEnvironment>();

                // Create a test configuration with dummy certificate data
                var testConfig = new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Certificates:AppServerPfxBase64"] = "MIIJgQIBAzCCCUcGCSqGSIb3DQEHAaCCCTgEggk0MIIJMDCCBWcGCSqGSIb3DQEHBqCCBVgwggVUAgEAMIIFTQYJKoZIhvcNAQcBMBwGCiqGSIb3DQEMAQYwDgQI", // Dummy base64
                        ["Certificates:AppServerCertPassword"] = "test-password"
                    })
                    .Build();

                return new CertificateGenerator(testConfig, logger, env);
            });

            // Mock ITenantContext to provide test context.
            // ParticipantId tracks LoggedInUser until something sets it, matching TenantContext.
            // Admin API tests rely on that fallback when X-On-Behalf-Of is absent.
            var loggedInUser = "test-user";
            string? explicitParticipantId = null;
            var mockTenantContext = new Mock<ITenantContext>();
            mockTenantContext.SetupProperty<string>(x => x.TenantId, TestTenantId);
            mockTenantContext.SetupGet(x => x.LoggedInUser).Returns(() => loggedInUser);
            mockTenantContext
                .SetupSet(x => x.LoggedInUser = It.IsAny<string>())
                .Callback<string>(value => loggedInUser = value);
            mockTenantContext.SetupGet(x => x.ParticipantId)
                .Returns(() => explicitParticipantId ?? loggedInUser);
            mockTenantContext
                .SetupSet(x => x.ParticipantId = It.IsAny<string>())
                .Callback<string>(value => explicitParticipantId = value);
            // Settable so the auth handlers' value survives, and defaulted to the credential the
            // integration tests actually authenticate with.
            mockTenantContext.SetupProperty(x => x.UserType, UserType.UserApiKey);
            mockTenantContext.SetupProperty<IEnumerable<string>>(x => x.AuthorizedTenantIds, new List<string> { TestTenantId, "99x.io" });
            mockTenantContext.SetupProperty<string[]>(x => x.UserRoles, new[] { "SysAdmin", "TenantAdmin", "TenantUser" });
            // Must be a tracked (stateful) property like the others above: RequireApiKeyFilter reads
            // this back to decide whether a caller presented an API key. An unstubbed Moq property
            // setter is a silent no-op, so without SetupProperty here, every write to Authorization
            // from AdminEndpointAuthenticationHandler would be lost and every route gated by
            // RequireApiKeyFilter would incorrectly look like a keyless caller.
            mockTenantContext.SetupProperty<string?>(x => x.Authorization, null);
            // Tracked for the same reason: the share filters read back what AdminOnBehalfOfBinder wrote.
            mockTenantContext.SetupProperty<string?>(x => x.OnBehalfOf, null);
            if (_temporalFixture != null)
            {
                mockTenantContext
                    .Setup(x => x.GetTemporalConfigAsync())
                    .Returns(() => Task.FromResult(new TemporalConfig
                    {
                        FlowServerUrl = _temporalFixture.TargetHost,
                        FlowServerNamespace = _temporalFixture.Namespace
                    }));
            }
            RemoveService<ITenantContext>(services);
            services.AddSingleton(mockTenantContext.Object);

            // Seed the test tenant in the database if it does not exist
            var mongoClient = _mongoFixture.MongoClientService.GetClient();
            var database = mongoClient.GetDatabase(_mongoFixture.MongoConfig.DatabaseName);
            var tenantsCollection = database.GetCollection<Tenant>("tenants");
            var tenantsToSeed = new[] { TestTenantId, "99x.io" };
            foreach (var tenantId in tenantsToSeed)
            {
                var filter = Builders<Tenant>.Filter.Eq(t => t.TenantId, tenantId);
                var existingTenant = tenantsCollection.FindSync(filter).FirstOrDefault();
                if (existingTenant == null)
                {
                    tenantsCollection.InsertOne(new Tenant
                    {
                        Id = ObjectId.GenerateNewId().ToString(),
                        TenantId = tenantId,
                        Name = tenantId == TestTenantId ? "Test Tenant" : "99x.io Tenant",
                        Domain = tenantId == TestTenantId ? "test-tenant.example.com" : "99x.io",
                        CreatedAt = DateTime.UtcNow,
                        CreatedBy = "test-user",
                        UpdatedAt = DateTime.UtcNow
                    });
                }
            }

            // Configure logging to reduce noise in tests
            services.AddLogging(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Warning));

            // Register test authentication handler as default
            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = "Test";
                options.DefaultChallengeScheme = "Test";
                options.DefaultScheme = "Test";
            })
            .AddScheme<TestAuthenticationOptions, TestAuthHandler>("Test", options => { });

            // Override AgentApi certificate authentication policy to use test authentication
            services.AddAuthorization(options =>
            {
                // Override AgentApi policy
                options.AddPolicy("RequireCertificate", policy =>
                {
                    policy.AuthenticationSchemes.Clear();
                    policy.AuthenticationSchemes.Add("Test"); // Use test auth instead of certificate auth
                    policy.RequireAuthenticatedUser();
                });

                options.AddPolicy("RequireCertificateSysAdmin", policy =>
                {
                    policy.AuthenticationSchemes.Clear();
                    policy.AuthenticationSchemes.Add("Test");
                    policy.RequireAuthenticatedUser();
                    policy.RequireRole(SystemRoles.SysAdmin);
                });

                options.AddPolicy("RequireCertificateTenantAdmin", policy =>
                {
                    policy.AuthenticationSchemes.Clear();
                    policy.AuthenticationSchemes.Add("Test");
                    policy.RequireAuthenticatedUser();
                    policy.RequireRole(SystemRoles.SysAdmin, SystemRoles.TenantAdmin);
                });

                // Override WebApi policies to use test authentication instead of JWT
                options.AddPolicy("RequireTokenAuth", policy =>
                {
                    policy.AuthenticationSchemes.Clear();
                    policy.AuthenticationSchemes.Add("Test");
                    policy.RequireAuthenticatedUser();
                });

                options.AddPolicy("RequireTenantAuth", policy =>
                {
                    policy.AuthenticationSchemes.Clear();
                    policy.AuthenticationSchemes.Add("Test");
                    policy.RequireAuthenticatedUser();
                });

                options.AddPolicy("RequireTenantAuthWithoutConfig", policy =>
                {
                    policy.AuthenticationSchemes.Clear();
                    policy.AuthenticationSchemes.Add("Test");
                    policy.RequireAuthenticatedUser();
                });

                options.AddPolicy("RequireSysAdmin", policy =>
                {
                    policy.AuthenticationSchemes.Clear();
                    policy.AuthenticationSchemes.Add("Test");
                    policy.RequireAuthenticatedUser();
                });

                options.AddPolicy("RequireTenantAdmin", policy =>
                {
                    policy.AuthenticationSchemes.Clear();
                    policy.AuthenticationSchemes.Add("Test");
                    policy.RequireAuthenticatedUser();
                });
            });

            // Mock IAuthProvider and IAuthProviderFactory for token validation
            var mockAuthProvider = new Mock<IAuthProvider>();
            mockAuthProvider.Setup(x => x.ValidateToken(It.IsAny<string>())).ReturnsAsync((true, "test-user"));
            services.AddSingleton<IAuthProvider>(mockAuthProvider.Object);

            var mockAuthProviderFactory = new Mock<IAuthProviderFactory>();
            mockAuthProviderFactory.Setup(x => x.GetProvider()).Returns(mockAuthProvider.Object);
            services.AddSingleton<IAuthProviderFactory>(mockAuthProviderFactory.Object);
        });
    }

    private static async IAsyncEnumerable<ITemporalClient> EmptyTemporalClients()
    {
        yield break;
    }

    /// <summary>
    /// Locates appsettings.Tests.json by checking the test assembly output directory first
    /// (where the csproj copies it) and then a couple of source-relative fallbacks.
    /// </summary>
    private static string? ResolveTestConfigPath()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "appsettings.Tests.json"),
            Path.Combine(Directory.GetCurrentDirectory(), "appsettings.Tests.json"),
            Path.Combine(Directory.GetCurrentDirectory(), "XiansAi.Server.Tests", "appsettings.Tests.json")
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    private static void RemoveService<T>(IServiceCollection services)
    {
        var descriptors = services.Where(d => d.ServiceType == typeof(T)).ToList();
        foreach (var descriptor in descriptors)
        {
            services.Remove(descriptor);
        }
    }

    public string GetTestTenantId() => TestTenantId;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            // MongoDbFixture will be disposed by the test class
        }
        base.Dispose(disposing);
    }
}
