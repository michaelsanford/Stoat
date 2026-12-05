using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stoat.App.Controls;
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
    [NotifyPropertyChangedFor(nameof(Name), nameof(Environment), nameof(ClusterId), nameof(Detail), nameof(AutomationName), nameof(DeletePrompt), nameof(EditName), nameof(DeleteName))]
    public partial ConnectionProfile Connection { get; internal set; }

    public string Name => Connection.Name;

    public EnvironmentKind Environment => Connection.Environment;

    public string ClusterId => Connection.ClusterId;

    /// <summary>"acme-prod · ca-central-1".</summary>
    public string Detail => $"{Connection.AwsProfile} · {Connection.Region}";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AutomationName))]
    public partial bool IsActive { get; internal set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AutomationName))]
    public partial StatusDotKind Status { get; internal set; }

    /// <summary>Inline delete confirmation is showing.</summary>
    [ObservableProperty]
    public partial bool IsConfirmingDelete { get; private set; }

    public string AutomationName =>
        $"{Name}, {EnvBadge.Label(Environment)}, cluster {ClusterId}" + (IsActive ? ", active" : string.Empty);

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
public sealed partial class ConnectionsViewModel : ObservableObject
{
    private readonly IConnectionStore _store;

    public ConnectionsViewModel(IConnectionStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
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
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or FormatException)
        {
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
            i.Connection.AwsProfile == awsProfile
            && string.Equals(i.Connection.Region, region, StringComparison.OrdinalIgnoreCase)
            && i.Connection.ClusterId == clusterId);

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

        RaiseCountChanged();
        await PersistAsync();
    }

    private async Task PersistAsync()
    {
        Error = null;
        var snapshot = Profiles;
        try
        {
            await Task.Run(() => _store.SaveAsync(snapshot, CancellationToken.None));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Error = "Could not save connections. " + Display.Failure(ex);
        }
    }

    private void RaiseCountChanged()
    {
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasItems));
    }
}
