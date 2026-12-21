using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stoat.App.Controls;
using Stoat.Core.Auth;
using Stoat.Core.Connections;

namespace Stoat.App.ViewModels;

/// <summary>A saved connection in the explorer.</summary>
public sealed partial class ConnectionItemViewModel : ObservableObject
{
    private readonly ConnectionsViewModel _owner;

    internal ConnectionItemViewModel(ConnectionsViewModel owner, ConnectionProfile connection)
    {
        _owner = owner;
        Connection = connection;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Name), nameof(Environment), nameof(ClusterId), nameof(IsLocalPostgres), nameof(Detail), nameof(AutomationName), nameof(DeletePrompt), nameof(EditName), nameof(DeleteName))]
    public partial ConnectionProfile Connection { get; internal set; }

    public string Name => Connection.Name;

    public EnvironmentKind Environment => Connection.Environment;

    public string ClusterId => Connection.ClusterId;

    public bool IsLocalPostgres => Connection.IsLocalPostgres;

    /// <summary>"acme-prod · ca-central-1" or "localhost:5432 · appdb".</summary>
    public string Detail => Connection.IsLocalPostgres
        ? $"{Connection.Host}:{Connection.EffectivePort} · {Connection.EffectiveDatabase}"
        : $"{Connection.AwsProfile} · {Connection.Region}";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AutomationName))]
    public partial bool IsActive { get; internal set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AutomationName))]
    public partial StatusDotKind Status { get; internal set; }

    /// <summary>Inline delete confirmation is showing.</summary>
    [ObservableProperty]
    public partial bool IsConfirmingDelete { get; private set; }

    public string AutomationName => Connection.IsLocalPostgres
        ? $"{Name}, {EnvBadge.Label(Environment)}, local PostgreSQL {Connection.Host}:{Connection.EffectivePort}, database {Connection.EffectiveDatabase}" + (IsActive ? ", active" : string.Empty)
        : $"{Name}, {EnvBadge.Label(Environment)}, cluster {ClusterId}" + (IsActive ? ", active" : string.Empty);

    public string DeletePrompt => $"Delete {Name}?";

    public string EditName => $"Edit {Name}";

    public string DeleteName => $"Delete {Name}";

    [RelayCommand]
    private void Activate() => _owner.Activate(this);

    [RelayCommand]
    private void Edit() => _owner.RequestEdit(this);

    [RelayCommand]
    private void RequestDelete() => IsConfirmingDelete = true;

    [RelayCommand]
    private void CancelDelete() => IsConfirmingDelete = false;

    [RelayCommand]
    private Task ConfirmDeleteAsync()
    {
        IsConfirmingDelete = false;
        return _owner.DeleteAsync(this);
    }
}

/// <summary>Saved connections from <see cref="IConnectionStore"/>: list, activate, add, edit and delete.</summary>
/// <remarks>
/// Saves run one at a time on the UI thread's context, newest list last, so an older list can never overwrite a newer
/// one. If the saved list could not be read, nothing is written until it can be: the next save reads it again and keeps
/// every saved connection this session did not delete.
/// </remarks>
public sealed partial class ConnectionsViewModel : ObservableObject
{
    private readonly IConnectionStore _store;
    private readonly ILocalPasswordStore? _localPasswords;
    private readonly HashSet<Guid> _deletedIds = [];
    private bool _loadFailed;
    private bool _saving;
    private IReadOnlyList<ConnectionProfile>? _pendingSave;
    private Task _saveLoop = Task.CompletedTask;

    public ConnectionsViewModel(IConnectionStore store, ILocalPasswordStore? localPasswords = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _localPasswords = localPasswords;
    }

    /// <summary>Raised when the user asks to edit a connection.</summary>
    public event EventHandler<ConnectionProfile>? EditRequested;

    public ObservableCollection<ConnectionItemViewModel> Items { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty), nameof(HasItems))]
    public partial bool IsLoaded { get; private set; }

    /// <summary>Loaded and nothing saved yet: the explorer shows discovered profiles instead.</summary>
    public bool IsEmpty => IsLoaded && Items.Count == 0;

    public bool HasItems => Items.Count > 0;

    [ObservableProperty]
    public partial string? Error { get; private set; }

    [ObservableProperty]
    public partial ConnectionItemViewModel? Active { get; private set; }

    public IReadOnlyList<ConnectionProfile> Profiles => Items.Select(i => i.Connection).ToList();

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        Error = null;
        try
        {
            var list = await Task.Run(() => _store.LoadAsync(cancellationToken), cancellationToken);
            Items.Clear();
            foreach (var c in list)
            {
                Items.Add(new ConnectionItemViewModel(this, c));
            }

            _loadFailed = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or FormatException)
        {
            _loadFailed = true;
            Error = "Could not read saved connections. " + Display.Failure(ex);
        }
        finally
        {
            IsLoaded = true;
            RaiseCountChanged();
        }
    }

    /// <summary>Adds a new connection or replaces the one with the same id, then persists the list.</summary>
    public async Task<ConnectionItemViewModel> SaveAsync(ConnectionProfile connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var item = Items.FirstOrDefault(i => i.Connection.Id == connection.Id);
        if (item is null)
        {
            item = new ConnectionItemViewModel(this, connection);
            Items.Add(item);
        }
        else
        {
            item.Connection = connection;
        }

        RaiseCountChanged();
        await PersistAsync();
        return item;
    }

    public void Activate(ConnectionItemViewModel? item)
    {
        foreach (var i in Items)
        {
            i.IsActive = ReferenceEquals(i, item);
            if (!i.IsActive)
            {
                i.Status = StatusDotKind.Idle;
            }
        }

        Active = item;
    }

    public ConnectionItemViewModel? Find(string awsProfile, string region, string clusterId) =>
        Items.FirstOrDefault(i =>
            !i.Connection.IsLocalPostgres
            && i.Connection.AwsProfile == awsProfile
            && string.Equals(i.Connection.Region, region, StringComparison.OrdinalIgnoreCase)
            && i.Connection.ClusterId == clusterId);

    public ConnectionItemViewModel? FindLocal(string host, int port, string database, string username) =>
        Items.FirstOrDefault(i =>
            i.Connection.IsLocalPostgres
            && HostsMatch(i.Connection.Host, host)
            && i.Connection.EffectivePort == port
            && string.Equals(i.Connection.EffectiveDatabase, database, StringComparison.Ordinal)
            && string.Equals(i.Connection.DbUser, username, StringComparison.Ordinal));

    private static bool HostsMatch(string a, string b) =>
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
        || (IsLoopbackAlias(a) && IsLoopbackAlias(b));

    private static bool IsLoopbackAlias(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
        || string.Equals(host, "127.0.0.1", StringComparison.Ordinal)
        || string.Equals(host, "::1", StringComparison.Ordinal);

    internal void RequestEdit(ConnectionItemViewModel item) => EditRequested?.Invoke(this, item.Connection);

    internal async Task DeleteAsync(ConnectionItemViewModel item)
    {
        if (!Items.Remove(item))
        {
            return;
        }

        if (ReferenceEquals(Active, item))
        {
            Activate(null);
        }

        _deletedIds.Add(item.Connection.Id);
        _localPasswords?.Remove(item.Connection.Id);
        RaiseCountChanged();
        await PersistAsync();
    }

    /// <summary>Completes when every save requested so far has finished.</summary>
    internal Task WhenSavedAsync() => _saveLoop;

    // Called on the UI thread. Records the newest list and starts the save loop if it is not running; the returned task
    // completes once a save at least as new as this list has finished.
    private Task PersistAsync()
    {
        _pendingSave = Profiles;
        if (!_saving)
        {
            _saving = true;
            _saveLoop = DrainSavesAsync();
        }

        return _saveLoop;
    }

    private async Task DrainSavesAsync()
    {
        try
        {
            while (_pendingSave is not null)
            {
                _pendingSave = null;
                Error = null;
                try
                {
                    if (_loadFailed)
                    {
                        var saved = await Task.Run(() => _store.LoadAsync(CancellationToken.None));
                        KeepSaved(saved);
                        _loadFailed = false;
                    }

                    var snapshot = Profiles;
                    await Task.Run(() => _store.SaveAsync(snapshot, CancellationToken.None));
                }
                catch (NewerConnectionsFileException)
                {
                    Error = "Saved connections were written by a newer version of Stoat, so changes are kept for this session only. Update Stoat to save them.";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or FormatException)
                {
                    Error = _loadFailed
                        ? "Could not read saved connections, so changes are kept for this session only and nothing was overwritten. " + Display.Failure(ex)
                        : "Could not save connections. " + Display.Failure(ex);
                }
            }
        }
        finally
        {
            _saving = false;
        }
    }

    // Adds back saved connections this session never saw (the first read failed), unless the user deleted them since.
    private void KeepSaved(IReadOnlyList<ConnectionProfile> saved)
    {
        var known = Items.Select(i => i.Connection.Id).ToHashSet();
        foreach (var connection in saved)
        {
            if (!known.Contains(connection.Id) && !_deletedIds.Contains(connection.Id))
            {
                Items.Add(new ConnectionItemViewModel(this, connection));
            }
        }

        RaiseCountChanged();
    }

    private void RaiseCountChanged()
    {
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasItems));
    }
}
