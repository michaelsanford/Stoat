namespace Stoat.Core.Aws;

/// <summary>
/// The live AWS configuration read from the shared config and credentials files. Files are read on the thread pool;
/// a missing file counts as empty. Both files are watched; bursts of changes (including editors that save by writing
/// a temporary file and renaming it) are collapsed by a debounce, and <see cref="Changed"/> is raised only when the
/// parsed snapshot differs from <see cref="Current"/>. A folder that does not exist yet is watched for creation.
/// </summary>
/// <remarks>
/// Construction does not read the files: <see cref="Current"/> starts empty, so call <see cref="ReloadAsync"/> once
/// for the initial load. Read and watch failures never throw from the watcher; they appear as diagnostics.
/// </remarks>
public sealed class AwsConfigFileSource : IAwsConfigSource
{
    private const int ReadAttempts = 3;
    private const int MaxConfigFileBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan ReadRetryDelay = TimeSpan.FromMilliseconds(25);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _watchLock = new();
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Debouncer _debouncer;
    private readonly StringComparer _pathComparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
    private AwsConfigSnapshot _current;
    private ConfigDiagnostic? _watchProblem;
    private Task _lastWatcherReload = Task.CompletedTask;
    private int _reloadCount;
    private volatile bool _disposed;

    /// <summary>The files for the current user (see <see cref="AwsConfigFiles.Resolve()"/>), watched with the default debounce.</summary>
    public AwsConfigFileSource()
        : this(AwsConfigFiles.Resolve())
    {
    }

    /// <summary>Creates a live AWS config source for the specified paths.</summary>
    /// <param name="paths">Files to read and watch.</param>
    /// <param name="timeProvider">Clock for the debounce; <see cref="TimeProvider.System"/> when null.</param>
    /// <param name="debounce">Quiet period after the last file event; <see cref="DefaultDebounce"/> when null.</param>
    public AwsConfigFileSource(AwsConfigFilePaths paths, TimeProvider? timeProvider = null, TimeSpan? debounce = null)
        : this(paths, timeProvider, debounce, watch: true)
    {
    }

    /// <summary>Reads and watches explicit file paths.</summary>
    public AwsConfigFileSource(string configFile, string credentialsFile, TimeProvider? timeProvider = null, TimeSpan? debounce = null)
        : this(new AwsConfigFilePaths(configFile, credentialsFile), timeProvider, debounce, watch: true)
    {
    }

    /// <summary>Test constructor: <paramref name="watch"/> false skips the file-system watchers.</summary>
    internal AwsConfigFileSource(AwsConfigFilePaths paths, TimeProvider? timeProvider, TimeSpan? debounce, bool watch)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentException.ThrowIfNullOrWhiteSpace(paths.ConfigFile);
        ArgumentException.ThrowIfNullOrWhiteSpace(paths.CredentialsFile);
        Paths = new AwsConfigFilePaths(Path.GetFullPath(paths.ConfigFile), Path.GetFullPath(paths.CredentialsFile));
        _current = AwsConfigSnapshot.Empty with
        {
            ConfigFilePath = Paths.ConfigFile,
            CredentialsFilePath = Paths.CredentialsFile,
        };
        _debouncer = new Debouncer(timeProvider ?? TimeProvider.System, debounce ?? DefaultDebounce, OnDebounced);

        if (watch)
        {
            foreach (var directory in new[] { Paths.ConfigFile, Paths.CredentialsFile }
                .Select(Path.GetDirectoryName)
                .OfType<string>()
                .Distinct(_pathComparer))
            {
                Arm(directory);
            }
        }
    }

    /// <summary>Default quiet period after the last file event before re-reading.</summary>
    public static TimeSpan DefaultDebounce { get; } = TimeSpan.FromMilliseconds(300);

    /// <summary>The files being read and watched, as full paths.</summary>
    public AwsConfigFilePaths Paths { get; }

    public AwsConfigSnapshot Current => Volatile.Read(ref _current);

    /// <summary>Raised on a thread-pool thread after a reload produces a different snapshot.</summary>
    public event EventHandler<AwsConfigSnapshot>? Changed;

    /// <summary>Number of completed reads, for tests.</summary>
    internal int ReloadCount => Volatile.Read(ref _reloadCount);

    /// <summary>The most recent reload started by the debounce, for tests.</summary>
    internal Task LastWatcherReload
    {
        get
        {
            lock (_watchLock)
            {
                return _lastWatcherReload;
            }
        }
    }

    /// <summary>Re-reads both files now. Raises <see cref="Changed"/> when the result differs from <see cref="Current"/>.</summary>
    public async Task<AwsConfigSnapshot> ReloadAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        AwsConfigSnapshot snapshot;
        bool changed;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var read = await Task.Run(() => ReadAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
            Interlocked.Increment(ref _reloadCount);
            changed = !AwsConfigSnapshotComparer.AreEquivalent(Current, read);
            if (changed)
            {
                Volatile.Write(ref _current, read);
            }

            snapshot = Current;
        }
        finally
        {
            _gate.Release();
        }

        if (changed && !_disposed)
        {
            Changed?.Invoke(this, snapshot);
        }

        return snapshot;
    }

    public void Dispose()
    {
        Task? pendingReload = null;
        lock (_watchLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var watcher in _watchers)
            {
                watcher.Dispose();
            }

            _watchers.Clear();
            pendingReload = _lastWatcherReload;
        }

        _debouncer.Dispose();
        using (_disposeCts)
        {
            _disposeCts.Cancel();
        }

        // Wait briefly for any in-flight reload using _gate to finish before disposing _gate.
        if (_gate.Wait(TimeSpan.FromSeconds(1)))
        {
            _gate.Dispose();
        }
        else if (pendingReload is { IsCompleted: true })
        {
            _gate.Dispose();
        }
    }

    /// <summary>Records a file event: starts or restarts the debounce. Called by the watchers, and by tests.</summary>
    internal void NotifyFileSystemEvent() => _debouncer.Trigger();

    private void OnDebounced()
    {
        lock (_watchLock)
        {
            if (_disposed)
            {
                return;
            }

            _lastWatcherReload = ReloadFromWatcherAsync(_disposeCts.Token);
        }
    }

    private async Task ReloadFromWatcherAsync(CancellationToken cancellationToken)
    {
        try
        {
            await ReloadAsync(cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The watcher path must never throw: cancellation, disposal and subscriber errors are dropped.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            // The watcher path must never throw: cancellation, disposal and subscriber errors are dropped.
        }
    }

    private async Task<AwsConfigSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        var (configText, configError) = await ReadFileAsync(Paths.ConfigFile, cancellationToken).ConfigureAwait(false);
        var (credentialsText, credentialsError) =
            await ReadFileAsync(Paths.CredentialsFile, cancellationToken).ConfigureAwait(false);
        var parsed = AwsConfigParser.Parse(configText, credentialsText, Paths.ConfigFile, Paths.CredentialsFile);

        ConfigDiagnostic?[] extra = [configError, credentialsError, Volatile.Read(ref _watchProblem)];
        if (extra.All(d => d is null))
        {
            return parsed;
        }

        return parsed with { Diagnostics = [.. extra.OfType<ConfigDiagnostic>(), .. parsed.Diagnostics] };
    }

    private static async Task<(string? Text, ConfigDiagnostic? Error)> ReadFileAsync(string path, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                // Share everything so an editor that is writing or replacing the file is not blocked by us.
                await using var stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    4096,
                    useAsync: true);
                var text = await Settings.SecureFileSystem
                    .ReadTextBoundedAsync(stream, MaxConfigFileBytes, detectEncodingFromByteOrderMarks: true, cancellationToken)
                    .ConfigureAwait(false);
                return (text, null);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return (null, null);
            }
            catch (IOException) when (attempt < ReadAttempts)
            {
                // Often a transient sharing violation while an editor saves; the debounce usually avoids it.
                await Task.Delay(ReadRetryDelay, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                return (null, new ConfigDiagnostic(DiagnosticSeverity.Error, path, 0, $"Could not read the file: {ex.Message}"));
            }
        }
    }

    private bool IsWatchedFile(string? fullPath) =>
        fullPath is not null &&
        (_pathComparer.Equals(fullPath, Paths.ConfigFile) || _pathComparer.Equals(fullPath, Paths.CredentialsFile));

    /// <summary>Watches <paramref name="directory"/>, or its nearest existing ancestor until it is created.</summary>
    private void Arm(string directory)
    {
        lock (_watchLock)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                if (Directory.Exists(directory))
                {
                    WatchFiles(directory);
                    Volatile.Write(ref _watchProblem, null);
                    return;
                }

                var ancestor = Path.GetDirectoryName(directory);
                var child = directory;
                while (ancestor is not null && !Directory.Exists(ancestor))
                {
                    child = ancestor;
                    ancestor = Path.GetDirectoryName(ancestor);
                }

                if (ancestor is null)
                {
                    return;
                }

                WatchForFolder(ancestor, child, directory);

                // The folder may have appeared between the check and the watcher starting.
                if (Directory.Exists(child))
                {
                    RearmLocked(directory);
                }
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                Volatile.Write(
                    ref _watchProblem,
                    new ConfigDiagnostic(
                        DiagnosticSeverity.Info,
                        directory,
                        0,
                        "Changes to this folder are not being watched; use Re-read to pick up edits."));
            }
        }
    }

    private void WatchFiles(string directory)
    {
        var watcher = new FileSystemWatcher(directory)
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
        };
        watcher.Changed += (_, e) => Safely(() => OnFileEvent(e.FullPath));
        watcher.Created += (_, e) => Safely(() => OnFileEvent(e.FullPath));
        watcher.Deleted += (_, e) => Safely(() => OnFileEvent(e.FullPath));
        watcher.Renamed += (_, e) => Safely(() =>
        {
            if (IsWatchedFile(e.FullPath) || IsWatchedFile(e.OldFullPath))
            {
                NotifyFileSystemEvent();
            }
        });
        watcher.Error += (_, _) => Safely(() =>
        {
            // Buffer overflow or the folder went away: start again and re-read to catch anything missed.
            Rearm(watcher, directory);
            NotifyFileSystemEvent();
        });
        try
        {
            watcher.EnableRaisingEvents = true;
            _watchers.Add(watcher);
        }
        catch
        {
            watcher.Dispose();
            throw;
        }
    }

    private void WatchForFolder(string ancestor, string child, string target)
    {
        var watcher = new FileSystemWatcher(ancestor)
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.DirectoryName,
        };

        void OnFolderEvent(string? fullPath)
        {
            if (fullPath is not null && _pathComparer.Equals(fullPath, child))
            {
                Rearm(watcher, target);
                NotifyFileSystemEvent();
            }
        }

        watcher.Created += (_, e) => Safely(() => OnFolderEvent(e.FullPath));
        watcher.Renamed += (_, e) => Safely(() => OnFolderEvent(e.FullPath));
        watcher.Error += (_, _) => Safely(() => Rearm(watcher, target));
        try
        {
            watcher.EnableRaisingEvents = true;
            _watchers.Add(watcher);
        }
        catch
        {
            watcher.Dispose();
            throw;
        }
    }

    private void OnFileEvent(string? fullPath)
    {
        if (IsWatchedFile(fullPath))
        {
            NotifyFileSystemEvent();
        }
    }

    private void Rearm(FileSystemWatcher old, string directory)
    {
        lock (_watchLock)
        {
            if (_disposed || !_watchers.Remove(old))
            {
                return;
            }

            old.Dispose();
        }

        Arm(directory);
    }

    // Caller holds _watchLock; the newest watcher is the ancestor watcher just added.
    private void RearmLocked(string directory)
    {
        var last = _watchers[^1];
        _watchers.RemoveAt(_watchers.Count - 1);
        last.Dispose();
        Arm(directory);
        NotifyFileSystemEvent();
    }

    private static void Safely(Action action)
    {
        try
        {
            action();
        }
#pragma warning disable CA1031 // Watcher callbacks run on runtime threads; an exception there would crash the process.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            // Watcher callbacks run on runtime threads; non-fatal errors are dropped.
        }
    }
}
