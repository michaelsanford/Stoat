using Stoat.App.Services;
using Stoat.App.Tests.Fakes;
using Stoat.Core.Connections;
using Stoat.Core.Execution;

namespace Stoat.App.Tests.Services;

public sealed class QueryHostTests
{
    private static readonly ConnectionProfile Profile = Sample.Connection("dev", EnvironmentKind.Dev);

    [Fact]
    public async Task RetireAsync_waits_for_all_active_leases_and_rejects_new_acquires()
    {
        var session = new FakeTokenSession(Profile);
        var executor = new SpyExecutor(Profile);
        var host = new QueryHost(session, executor);

        var lease1 = host.Acquire()!;
        var lease2 = host.Acquire()!;
        Assert.Equal(2, host.Leases);
        Assert.Same(executor, lease1.Executor);

        await host.RetireAsync();
        Assert.Null(host.Acquire());
        Assert.Equal(0, executor.DisposeCalls);
        Assert.False(session.Disposed);

        lease1.Dispose();
        lease1.Dispose(); // Idempotent.
        Assert.Equal(1, host.Leases);
        Assert.Throws<ObjectDisposedException>(() => lease1.Executor);
        Assert.Equal(0, executor.DisposeCalls);
        Assert.False(session.Disposed);

        lease2.Dispose();
        Assert.Equal(0, host.Leases);

        await executor.DisposedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(1, executor.DisposeCalls);
        Assert.True(session.Disposed);
    }

    [Fact]
    public async Task RetireAsync_with_no_leases_disposes_once_and_ignores_second_retire()
    {
        var session = new FakeTokenSession(Profile);
        var executor = new SpyExecutor(Profile);
        var host = new QueryHost(session, executor);

        await host.RetireAsync();
        await host.RetireAsync();

        Assert.Equal(1, executor.DisposeCalls);
        Assert.True(session.Disposed);
    }

    [Fact]
    public async Task Session_still_disposes_if_executor_dispose_throws_object_disposed()
    {
        var session = new FakeTokenSession(Profile);
        var executor = new SpyExecutor(Profile) { ThrowObjectDisposed = true };
        var host = new QueryHost(session, executor);

        await host.RetireAsync();

        Assert.Equal(1, executor.DisposeCalls);
        Assert.True(session.Disposed);
    }

    private sealed class SpyExecutor(ConnectionProfile connection) : IQueryExecutor
    {
        public ConnectionProfile Connection { get; } = connection;

        public int DisposeCalls { get; private set; }

        public bool ThrowObjectDisposed { get; set; }

        public TaskCompletionSource DisposedSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<QueryBatchResult> ExecuteAsync(QueryRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask DisposeAsync()
        {
            DisposeCalls++;
            DisposedSignal.TrySetResult();
            ObjectDisposedException.ThrowIf(ThrowObjectDisposed, this);

            return ValueTask.CompletedTask;
        }
    }
}
