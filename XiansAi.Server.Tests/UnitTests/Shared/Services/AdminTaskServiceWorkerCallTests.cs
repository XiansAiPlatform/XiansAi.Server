using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shared.Services;
using Shared.Exceptions;
using Shared.Utils.Services;
using Shared.Utils.Temporal;
using Temporalio.Exceptions;
using Xunit;

namespace Tests.UnitTests.Shared.Services;

/// <summary>
/// A missing task worker is reported as 503. A real error from a worker that answered
/// late must not be rewritten as "worker is not available".
/// </summary>
public class AdminTaskServiceWorkerCallTests
{
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromMilliseconds(50);

    [Fact]
    public async Task CallWorkerAsync_WhenTheCallNeverCompletes_ReportsTheWorkerUnavailable()
    {
        var exception = await Assert.ThrowsAsync<AdminTaskService.WorkerUnavailableException>(() =>
            AdminTaskService.CallWorkerAsync<int>(
                "wf-1",
                async token =>
                {
                    await Task.Delay(Timeout.Infinite, token);
                    return 0;
                },
                ShortTimeout));

        Assert.IsAssignableFrom<OperationCanceledException>(exception.InnerException);
    }

    [Fact]
    public async Task CallWorkerAsync_WhenTemporalReportsNoPoller_ReportsTheWorkerUnavailable()
    {
        var rpc = new RpcException(
            RpcException.StatusCode.FailedPrecondition,
            "no poller seen for task queue recently, worker may be down",
            null!);

        var exception = await Assert.ThrowsAsync<AdminTaskService.WorkerUnavailableException>(() =>
            AdminTaskService.CallWorkerAsync<int>("wf-1", _ => throw rpc, ShortTimeout));

        Assert.Same(rpc, exception.InnerException);
    }

    [Fact]
    public async Task CallWorkerAsync_WhenThePollerMessageIsWrapped_ReportsTheWorkerUnavailable()
    {
        var rpc = new RpcException(
            RpcException.StatusCode.FailedPrecondition,
            "worker may be down",
            null!);
        var wrapped = new InvalidOperationException("query failed", rpc);

        var exception = await Assert.ThrowsAsync<AdminTaskService.WorkerUnavailableException>(() =>
            AdminTaskService.CallWorkerAsync<int>("wf-1", _ => throw wrapped, ShortTimeout));

        Assert.Same(wrapped, exception.InnerException);
    }

    [Fact]
    public async Task CallWorkerAsync_WhenARealErrorArrivesAfterTheTimeout_KeepsThatError()
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AdminTaskService.CallWorkerAsync<int>(
                "wf-1",
                async token =>
                {
                    var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var registration = token.Register(() => cancelled.TrySetResult());
                    await cancelled.Task;
                    throw new InvalidOperationException("query rejected");
                },
                ShortTimeout));

        Assert.Equal("query rejected", exception.Message);
    }

    [Fact]
    public async Task CallWorkerAsync_WhenTheRpcIsCancelledByOurTimeout_ReportsTheWorkerUnavailable()
    {
        var exception = await Assert.ThrowsAsync<AdminTaskService.WorkerUnavailableException>(() =>
            AdminTaskService.CallWorkerAsync<int>(
                "wf-1",
                async token =>
                {
                    var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var registration = token.Register(() => cancelled.TrySetResult());
                    await cancelled.Task;
                    throw new RpcException(RpcException.StatusCode.Cancelled, "operation was canceled", null!);
                },
                ShortTimeout));

        var rpc = Assert.IsType<RpcException>(exception.InnerException);
        Assert.Equal(RpcException.StatusCode.Cancelled, rpc.Code);
    }

    [Fact]
    public async Task CallWorkerAsync_WhenTheRpcIsCancelledBeforeOurTimeout_KeepsThatError()
    {
        var rpc = new RpcException(RpcException.StatusCode.Cancelled, "operation was canceled", null!);

        var exception = await Assert.ThrowsAsync<RpcException>(() =>
            AdminTaskService.CallWorkerAsync<int>("wf-1", _ => throw rpc, ShortTimeout));

        Assert.Same(rpc, exception);
    }

    [Fact]
    public void WorkerUnavailable_ReturnsServiceUnavailableWithTheWorkerMessage()
    {
        var cause = new InvalidOperationException("no poller seen for task queue recently");

        var result = CreateService().WorkerUnavailable<object>(
            "wf-1",
            new AdminTaskService.WorkerUnavailableException("wf-1", cause));

        Assert.False(result.IsSuccess);
        Assert.Equal(StatusCode.ServiceUnavailable, result.StatusCode);
        Assert.Equal(AdminTaskService.WorkerUnavailableMessage, result.ErrorMessage);
    }

    [Fact]
    public void TaskCallFailed_WhenTheWorkerIsMissing_Returns503()
    {
        var ex = new AdminTaskService.WorkerUnavailableException("wf-1", new InvalidOperationException("no poller"));

        Assert.Equal(StatusCode.ServiceUnavailable, CreateService().TaskCallFailed<object>(ex, "wf-1", "update draft").StatusCode);
    }

    [Fact]
    public void TaskCallFailed_WhenTheWorkflowDoesNotExist_Returns404()
    {
        var ex = new RpcException(RpcException.StatusCode.NotFound, "workflow not found for ID: wf-1", null!);

        Assert.Equal(StatusCode.NotFound, CreateService().TaskCallFailed<object>(ex, "wf-1", "retrieve task").StatusCode);
    }

    [Fact]
    public void TaskCallFailed_WhenTheWorkflowIsAlreadyClosed_Returns409()
    {
        var ex = new RpcException(RpcException.StatusCode.NotFound, "workflow execution already completed", null!);

        Assert.Equal(StatusCode.Conflict, CreateService().TaskCallFailed<object>(ex, "wf-1", "perform action").StatusCode);
    }

    [Fact]
    public void TaskCallFailed_WhenTheIdIsMalformed_Returns400()
    {
        var ex = new InvalidWorkflowIdentifierException("bad", "bad id");

        Assert.Equal(StatusCode.BadRequest, CreateService().TaskCallFailed<object>(ex, "bad", "retrieve task").StatusCode);
    }

    [Fact]
    public void TaskCallFailed_WhenTheErrorIsUnexpected_Returns500()
    {
        var ex = new InvalidOperationException("boom");

        var result = CreateService().TaskCallFailed<object>(ex, "wf-1", "retrieve task");

        Assert.Equal(StatusCode.InternalServerError, result.StatusCode);
        Assert.DoesNotContain("boom", result.ErrorMessage);
    }

    private static AdminTaskService CreateService() => new(
        Mock.Of<ITemporalGatewayFactory>(),
        NullLogger<AdminTaskService>.Instance);
}
