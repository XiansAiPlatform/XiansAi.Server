using System.Diagnostics;
using Shared.Configuration;
using Shared.Data.Models;
using Shared.Repositories;

namespace Shared.Services.Privacy;

/// <summary>
/// Background worker that runs due erasures. On each poll it atomically claims a batch with
/// <see cref="IPrivacyRequestRepository.ClaimDueBatchAsync"/>, so no two server instances run the same request, and
/// hands each one to <see cref="IPrivacyErasureProcessor"/> in its own DI scope. Registered only while
/// <c>Privacy:Enabled</c> is true.
/// </summary>
/// <remarks>
/// <para>An attempt that does not finish is retried with exponential backoff and jitter
/// (<see cref="PrivacyOptions.RetryBaseDelay"/> doubling up to <see cref="PrivacyOptions.RetryMaxDelay"/>). After
/// <see cref="PrivacyOptions.MaxAttempts"/> attempts, or at once when the request can never succeed, it is marked
/// failed for operations follow-up.</para>
/// <para>The lease is not extended while an erasure runs, so <see cref="PrivacyOptions.LeaseDuration"/> must be longer
/// than the slowest erasure. A request whose lease ran out is claimed again by a worker, and the first worker loses it
/// at its next write. A restart resumes requests the same way, because their lease expires.</para>
/// <para>Logs carry request IDs and counts only, never the person's identifiers.</para>
/// </remarks>
public sealed class PrivacyRequestWorker : BackgroundService
{
    private readonly PrivacyOptions _options;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<PrivacyRequestWorker> _logger;
    private readonly Func<double> _jitter;
    private readonly string _instanceId;

    public PrivacyRequestWorker(
        PrivacyOptions options,
        IServiceScopeFactory scopeFactory,
        TimeProvider timeProvider,
        ILogger<PrivacyRequestWorker> logger)
        : this(options, scopeFactory, timeProvider, logger, Random.Shared.NextDouble)
    {
    }

    // jitter returns a value in [0, 1) that spreads retries out. Tests pass a fixed value.
    internal PrivacyRequestWorker(
        PrivacyOptions options,
        IServiceScopeFactory scopeFactory,
        TimeProvider timeProvider,
        ILogger<PrivacyRequestWorker> logger,
        Func<double> jitter)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _jitter = jitter ?? throw new ArgumentNullException(nameof(jitter));
        _instanceId = $"{Environment.MachineName}:{Guid.NewGuid():N}";
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            return;
        }

        var pollInterval = TimeSpan.FromSeconds(_options.PollIntervalSeconds);
        _logger.LogInformation(
            "Privacy request worker started (instance {InstanceId}, poll interval {Interval}s).",
            _instanceId, pollInterval.TotalSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessDueAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError("Privacy request worker poll failed with {Error}", PrivacyErrorText.Describe(ex));
            }

            try
            {
                await Task.Delay(pollInterval, _timeProvider, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        _logger.LogInformation("Privacy request worker stopping (instance {InstanceId}).", _instanceId);
    }

    /// <summary>Claims one batch of due erasures and processes them. Returns what happened, for logs and tests.</summary>
    internal async Task<PrivacyWorkerTick> ProcessDueAsync(CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        List<PrivacyRequest> claimed;
        using (var scope = _scopeFactory.CreateScope())
        {
            var repository = scope.ServiceProvider.GetRequiredService<IPrivacyRequestRepository>();
            claimed = await repository.ClaimDueBatchAsync(_instanceId, Now(), _options.LeaseDuration, _options.BatchSize);
        }

        var tick = new PrivacyWorkerTick { Claimed = claimed.Count };
        foreach (var request in claimed)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            // Its own scope, so one request's repositories and contributors never carry state into the next.
            using var scope = _scopeFactory.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<IPrivacyRequestRepository>();
            var processor = scope.ServiceProvider.GetRequiredService<IPrivacyErasureProcessor>();
            tick.Add(await ProcessAsync(repository, processor, request, cancellationToken));
        }

        if (tick.Claimed > 0)
        {
            _logger.LogInformation(
                "Privacy request worker: {Claimed} claimed, {Completed} completed, {Retried} retried, {Failed} failed, " +
                "{LeaseLost} lost to another worker, in {Duration} ms",
                tick.Claimed, tick.Completed, tick.Retried, tick.Failed, tick.LeaseLost, stopwatch.ElapsedMilliseconds);
        }

        return tick;
    }

    private async Task<PrivacyErasureOutcomeKind> ProcessAsync(
        IPrivacyRequestRepository repository,
        IPrivacyErasureProcessor processor,
        PrivacyRequest request,
        CancellationToken cancellationToken)
    {
        var leaseId = request.LeaseId!;

        // The claim counts the attempt, so a request that crashed its worker every time still reaches the limit.
        if (request.Attempts > _options.MaxAttempts)
        {
            return await FailAsync(repository, request, leaseId, request.LastError ?? "The attempt limit was reached.");
        }

        PrivacyErasureOutcome outcome;
        try
        {
            outcome = await processor.ProcessAsync(request, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutting down: give the request back at once instead of waiting for the lease to run out.
            await repository.MarkRetryAsync(request.Id, leaseId, Now(), "The server was shutting down.");
            return PrivacyErasureOutcomeKind.Incomplete;
        }
        catch (Exception ex)
        {
            outcome = new PrivacyErasureOutcome(PrivacyErasureOutcomeKind.Incomplete, PrivacyErrorText.Describe(ex));
        }

        switch (outcome.Kind)
        {
            case PrivacyErasureOutcomeKind.Completed:
                _logger.LogInformation("Privacy erasure {RequestId} completed after {Attempts} attempt(s)", request.Id, request.Attempts);
                return PrivacyErasureOutcomeKind.Completed;

            case PrivacyErasureOutcomeKind.LeaseLost:
                _logger.LogWarning("Privacy erasure {RequestId}: lease lost to another worker; stopped", request.Id);
                return PrivacyErasureOutcomeKind.LeaseLost;

            case PrivacyErasureOutcomeKind.Rejected:
                return await FailAsync(repository, request, leaseId, outcome.Error);

            default:
                if (request.Attempts >= _options.MaxAttempts)
                {
                    return await FailAsync(repository, request, leaseId, outcome.Error);
                }

                var nextAttemptAt = Now().Add(RetryDelay(request.Attempts));
                if (!await repository.MarkRetryAsync(request.Id, leaseId, nextAttemptAt, outcome.Error))
                {
                    _logger.LogWarning("Privacy erasure {RequestId}: lease lost before the retry was scheduled", request.Id);
                    return PrivacyErasureOutcomeKind.LeaseLost;
                }

                _logger.LogInformation(
                    "Privacy erasure {RequestId}: attempt {Attempt} of {MaxAttempts} incomplete ({Error}); retrying at {NextAttempt:o}",
                    request.Id, request.Attempts, _options.MaxAttempts, outcome.Error, nextAttemptAt);
                return PrivacyErasureOutcomeKind.Incomplete;
        }
    }

    private async Task<PrivacyErasureOutcomeKind> FailAsync(
        IPrivacyRequestRepository repository, PrivacyRequest request, string leaseId, string? error)
    {
        if (!await repository.FailAsync(request.Id, leaseId, Now(), error))
        {
            _logger.LogWarning("Privacy erasure {RequestId}: lease lost before it could be marked failed", request.Id);
            return PrivacyErasureOutcomeKind.LeaseLost;
        }

        _logger.LogWarning(
            "Privacy erasure {RequestId} failed after {Attempts} attempt(s): {Error}. It needs follow-up before it expires.",
            request.Id, request.Attempts, error);
        return PrivacyErasureOutcomeKind.Rejected;
    }

    /// <summary>
    /// <see cref="PrivacyOptions.RetryBaseDelay"/> doubled per attempt, capped at <see cref="PrivacyOptions.RetryMaxDelay"/>,
    /// then spread between half and the full delay, so retries of many requests do not all land together.
    /// </summary>
    internal TimeSpan RetryDelay(int attempt)
    {
        var exponent = Math.Min(Math.Max(0, attempt - 1), 30);
        var delay = Math.Min(_options.RetryBaseDelay.TotalMilliseconds * Math.Pow(2, exponent), _options.RetryMaxDelay.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(delay * (0.5 + 0.5 * _jitter()));
    }

    private DateTime Now() => _timeProvider.GetUtcNow().UtcDateTime;
}

/// <summary>What one poll of <see cref="PrivacyRequestWorker"/> did.</summary>
internal sealed class PrivacyWorkerTick
{
    public int Claimed { get; init; }

    public int Completed { get; private set; }

    public int Retried { get; private set; }

    /// <summary>Marked failed: the attempt limit was reached or the request can never succeed.</summary>
    public int Failed { get; private set; }

    public int LeaseLost { get; private set; }

    public void Add(PrivacyErasureOutcomeKind kind)
    {
        switch (kind)
        {
            case PrivacyErasureOutcomeKind.Completed: Completed++; break;
            case PrivacyErasureOutcomeKind.Incomplete: Retried++; break;
            case PrivacyErasureOutcomeKind.Rejected: Failed++; break;
            case PrivacyErasureOutcomeKind.LeaseLost: LeaseLost++; break;
        }
    }
}
