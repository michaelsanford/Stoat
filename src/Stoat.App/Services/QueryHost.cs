using System.Diagnostics;
using Stoat.Core.Auth;
using Stoat.Core.Connections;
using Stoat.Core.Execution;

namespace Stoat.App.Services;

/// <summary>
/// The active connection's token session and query executor. When another connection becomes active the host is
/// retired: queries already running keep their executor and finish (or are cancelled by the user), and the executor and
/// session are disposed once the last one is done. Switching tabs therefore never kills a running query.
/// </summary>
public sealed class QueryHost
{
    private readonly Lock _gate = new();
    private int _leases;
    private bool _retired;
    private bool _disposed;

    public QueryHost(ITokenSession session, IQueryExecutor executor)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(executor);
        Session = session;
        Executor = executor;
    }

    public ITokenSession Session { get; }

    public IQueryExecutor Executor { get; }

    public ConnectionProfile Connection => Session.Connection;

    /// <summary>Running queries holding the executor.</summary>
    public int Leases
    {
        get
        {
            lock (_gate)
            {
                return _leases;
            }
        }
    }

    /// <summary>Holds the executor for one run; null once retired. Dispose the lease when the run ends.</summary>
    public Lease? Acquire()
    {
        lock (_gate)
        {
            if (_retired)
            {
                return null;
            }

            _leases++;
            return new Lease(this);
        }
    }

    /// <summary>No new runs; disposes the executor and session when the running ones finish.</summary>
    public Task RetireAsync()
    {
        lock (_gate)
        {
            _retired = true;
            if (_leases > 0 || _disposed)
            {
                return Task.CompletedTask;
            }

            _disposed = true;
        }

        return DisposeAllAsync();
    }

    private void Release()
    {
        lock (_gate)
        {
            _leases--;
            if (!_retired || _leases > 0 || _disposed)
            {
                return;
            }

            _disposed = true;
        }

        _ = DisposeAllAsync();
    }

    private async Task DisposeAllAsync()
    {
        try
        {
            await Executor.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Retiring runs unobserved: a fault here must not crash the app. The type name only, never the message.
            Trace.TraceWarning("QueryHost: executor dispose failed: {0}", ex.GetType().Name);
        }
        finally
        {
            try
            {
                await Session.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Trace.TraceWarning("QueryHost: session dispose failed: {0}", ex.GetType().Name);
            }
        }
    }

    /// <summary>One run's hold on the executor.</summary>
    public sealed class Lease : IDisposable
    {
        private QueryHost? _host;

        internal Lease(QueryHost host) => _host = host;

        public IQueryExecutor Executor => (_host ?? throw new ObjectDisposedException(nameof(Lease))).Executor;

        public void Dispose() => Interlocked.Exchange(ref _host, null)?.Release();
    }
}
