using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Stoat.App.Services;
using Stoat.App.ViewModels;

namespace Stoat.App.Views;

public partial class ConnectionFormView : UserControl
{
    private ConnectionFormViewModel? _vm;

    public ConnectionFormView()
    {
        InitializeComponent();
        // Tunnel, so Ctrl+Enter and Esc work from any field; an open drop-down still closes first on Esc.
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Dispatcher.UIThread.Post(() => NameBox.Focus(NavigationMethod.Tab), DispatcherPriority.Input);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnViewModelChanged;
        }

        _vm = DataContext as ConnectionFormViewModel;
        if (_vm is not null)
        {
            _vm.PropertyChanged += OnViewModelChanged;
        }
    }

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm is null)
        {
            return;
        }

        var command = Application.Current?.PlatformSettings?.HotkeyConfiguration.CommandModifiers ?? KeyModifiers.Control;
        if (e.Key == Key.Enter && e.KeyModifiers.HasFlag(command))
        {
            _vm.Save();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && !IsDropDownOpen(e.Source))
        {
            _vm.Cancel();
            e.Handled = true;
        }
    }

    private static bool IsDropDownOpen(object? source) =>
        (source as Visual)?.FindAncestorOfType<ComboBox>(includeSelf: true) is { IsDropDownOpen: true };

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ConnectionFormViewModel.FirstInvalidField) || _vm?.FirstInvalidField is not { } field)
        {
            return;
        }

        Control? target = field switch
        {
            ConnectionFields.Name => NameBox,
            ConnectionFields.AwsProfile => ProfileBox,
            ConnectionFields.Region => RegionBox,
            ConnectionFields.ClusterId => _vm.IsManualCluster ? ManualClusterBox : ClusterBox,
            ConnectionFields.Endpoint => LocalHostBox,
            ConnectionFields.Port => LocalPortBox,
            ConnectionFields.Database => LocalDatabaseBox,
            ConnectionFields.Username => LocalUsernameBox,
            ConnectionFields.CustomRole => RoleNameBox,
            ConnectionFields.TokenLifetime => LifetimeBox,
            _ => null,
        };
        target?.Focus(NavigationMethod.Tab);
    }
}
