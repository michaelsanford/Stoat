using Stoat.Core.Connections;

namespace Stoat.Core.Schema;

/// <summary>
/// One <see cref="SchemaCatalog"/> per saved connection, kept while the app runs so switching back to a connection
/// shows its catalogue at once. A connection edited to point elsewhere (profile, region, cluster or role) gets a fresh
/// catalog, since what the role can see may differ.
/// </summary>
/// <remarks>Thread-safe.</remarks>
public sealed class SchemaCatalogs : IAsyncDisposable, IDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, SchemaCatalog> _catalogs = [];
    private bool _disposed;

    /// <summary>
    /// Raised when any catalog's contents change, with that catalog as sender: on the thread pool for loads, on the
    /// caller's thread when <see cref="Get"/> replaces one or <see cref="Remove"/> drops one (the sender is the retired
    /// catalog). Not raised by <see cref="Dispose"/>. It may arrive on any thread, so handlers must not assume one.
    /// </summary>
    public event EventHandler? Changed;

    /// <summary>
    /// The catalog for <paramref name="connection"/>: the existing one when it reads the same target, otherwise a new
    /// one, which <b>replaces</b> and retires (cancels and disposes) the old one. Call it only with the current version
    /// of a connection (the active one, or one just saved): an older copy held by a tab or a finished run would retire
    /// the live catalog. Readers holding a copy use <see cref="Peek"/>. Throws once disposed.
    /// </summary>
    public SchemaCatalog Get(ConnectionProfile connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        SchemaCatalog? retired = null;
        SchemaCatalog catalog;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_catalogs.TryGetValue(connection.Id, out var existing) && SameTarget(existing.Connection, connection))
            {
                return existing;
            }

            retired = existing;
            catalog = new SchemaCatalog(connection);
            catalog.Changed += OnCatalogChanged;
            _catalogs[connection.Id] = catalog;
        }

        Retire(retired);
        return catalog;
    }

    /// <summary>
    /// The existing catalog for <paramref name="connection"/> when it reads the same target, otherwise null. Never
    /// creates or replaces one, so a stale copy of a connection cannot disturb the live catalog.
    /// </summary>
    public SchemaCatalog? Peek(ConnectionProfile? connection)
    {
        if (connection is null)
        {
            return null;
        }

        lock (_gate)
        {
            return _catalogs.TryGetValue(connection.Id, out var existing) && SameTarget(existing.Connection, connection)
                ? existing
                : null;
        }
    }

    /// <summary>The catalog for a connection id if one exists.</summary>
    public SchemaCatalog? Find(Guid connectionId)
    {
        lock (_gate)
        {
            return _catalogs.GetValueOrDefault(connectionId);
        }
    }

    /// <summary>Drops the catalog of a deleted connection.</summary>
    public void Remove(Guid connectionId)
    {
        SchemaCatalog? retired;
        lock (_gate)
        {
            _catalogs.Remove(connectionId, out retired);
        }

        Retire(retired);
    }

    public void Dispose()
    {
        SchemaCatalog[] all;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            all = [.. _catalogs.Values];
            _catalogs.Clear();
        }

        foreach (var c in all)
        {
            Retire(c, notify: false);
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>Whether two versions of a connection read the same catalogue as the same database role.</summary>
    public static bool SameTarget(ConnectionProfile a, ConnectionProfile b) =>
        a.Kind == b.Kind
        && a.AwsProfile == b.AwsProfile
        && a.Region == b.Region
        && a.ClusterId == b.ClusterId
        && a.Host == b.Host
        && a.EffectivePort == b.EffectivePort
        && a.EffectiveDatabase == b.EffectiveDatabase
        && a.DbUser == b.DbUser;

    private void Retire(SchemaCatalog? catalog, bool notify = true)
    {
        if (catalog is null)
        {
            return;
        }

        catalog.Changed -= OnCatalogChanged;
        // Cancels loads at once; disposing the introspector continues in the background and its faults are observed.
        _ = catalog.DisposeAsync().AsTask().ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        if (notify)
        {
            Changed?.Invoke(catalog, EventArgs.Empty);
        }
    }

    private void OnCatalogChanged(object? sender, EventArgs e) => Changed?.Invoke(sender, e);
}
