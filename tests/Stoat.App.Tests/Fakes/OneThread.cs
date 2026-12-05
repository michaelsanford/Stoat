using System.Collections.Concurrent;

namespace Stoat.App.Tests.Fakes;

/// <summary>
/// Runs an async test body on a dedicated thread whose synchronisation context brings every continuation back to it,
/// as the UI thread does. Needed where the body touches thread-bound objects (AvaloniaEdit documents) across awaits.
/// </summary>
internal static class OneThread
{
    public static Task Run(Func<Task> body)
    {
        ArgumentNullException.ThrowIfNull(body);
        var outcome = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var context = new PumpContext();
            SynchronizationContext.SetSynchronizationContext(context);
            Task task;
            try
            {
                task = body();
            }
            catch (Exception ex)
            {
                outcome.SetException(ex);
                return;
            }

            task.ContinueWith(_ => context.Complete(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            context.RunUntilComplete();
            if (task.IsFaulted)
            {
                outcome.SetException(task.Exception!.InnerExceptions);
            }
            else if (task.IsCanceled)
            {
                outcome.SetCanceled();
            }
            else
            {
                outcome.SetResult();
            }
        })
        {
            IsBackground = true,
            Name = "Test UI thread",
        };
        thread.Start();
        return outcome.Task;
    }

    private sealed class PumpContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];

        public override void Post(SendOrPostCallback d, object? state)
        {
            try
            {
                _queue.Add((d, state));
            }
            catch (InvalidOperationException)
            {
                // The test has finished; late continuations have nowhere to run.
            }
        }

        public override void Send(SendOrPostCallback d, object? state) =>
            throw new NotSupportedException("Send is not supported on the test thread.");

        public void Complete() => _queue.CompleteAdding();

        public void RunUntilComplete()
        {
            foreach (var (callback, state) in _queue.GetConsumingEnumerable())
            {
                callback(state);
            }
        }

        public void Dispose() => _queue.Dispose();
    }
}
