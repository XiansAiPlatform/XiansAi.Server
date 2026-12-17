namespace Features.Shared.Configuration;

/// <summary>
/// Console logger factory for code that runs before (or outside) the host's DI logging.
/// It reads the same "Logging" configuration as the host, so the console format
/// (Logging:Console:FormatterName, timestamps, single-line, JSON) is identical on every line.
/// </summary>
public static class BootstrapLogging
{
    /// <param name="configuration">
    /// The app configuration. When null (before the host exists), environment variables are
    /// used; by then they already include values loaded from .env files.
    /// </param>
    /// <param name="minimumLevel">Fallback level when no Logging:LogLevel is configured.</param>
    public static ILoggerFactory CreateLoggerFactory(
        IConfiguration? configuration = null,
        LogLevel minimumLevel = LogLevel.Information)
    {
        configuration ??= new ConfigurationBuilder().AddEnvironmentVariables().Build();
        return LoggerFactory.Create(lb => lb
            .SetMinimumLevel(minimumLevel)
            .AddConfiguration(configuration.GetSection("Logging"))
            .AddConsole());
    }
}
