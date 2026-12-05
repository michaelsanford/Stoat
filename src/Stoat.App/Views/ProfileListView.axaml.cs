using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Stoat.App.ViewModels;

namespace Stoat.App.Views;

public partial class ProfileListView : UserControl
{
    private ProfileSwitcherViewModel? _vm;

    public ProfileListView()
    {
        InitializeComponent();
        // Tunnel, so Up/Down/Enter reach the list before the filter box handles them.
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        RowList.AddHandler(PointerReleasedEvent, OnRowReleased, RoutingStrategies.Bubble, handledEventsToo: false);
    }

    /// <summary>Raised on Esc, so the host can close the popover and return focus to its trigger.</summary>
    public event EventHandler? CloseRequested;

    /// <summary>Puts focus in the filter box, where typing filters the list.</summary>
    public void FocusFilter()
    {
        ProfileFilter.Focus(NavigationMethod.Tab);
        ProfileFilter.CaretIndex = ProfileFilter.Text?.Length ?? 0;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnViewModelChanged;
        }

        _vm = DataContext as ProfileSwitcherViewModel;
        if (_vm is not null)
        {
            _vm.PropertyChanged += OnViewModelChanged;
        }
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProfileSwitcherViewModel.Highlighted) && _vm?.Highlighted is { } row
            && RowList.ContainerFromItem(row) is Control container)
        {
            container.BringIntoView();
        }
    }

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm is null || e.Source is Visual v && v.FindAncestorOfType<ComboBox>(includeSelf: true) is not null)
        {
            // Region picker keeps its own keys.
            return;
        }

        switch (e.Key)
        {
            case Key.Down:
                _vm.MoveHighlight(1);
                e.Handled = true;
                break;
            case Key.Up:
                _vm.MoveHighlight(-1);
                e.Handled = true;
                break;
            case Key.Enter:
                _vm.ActivateHighlighted();
                e.Handled = true;
                break;
            case Key.Escape:
                _vm.Close();
                CloseRequested?.Invoke(this, EventArgs.Empty);
                e.Handled = true;
                break;
            default:
                break;
        }
    }

    private void OnRowReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_vm is null || e.InitialPressMouseButton != MouseButton.Left || e.Source is not Visual source
            || source.FindAncestorOfType<ComboBox>(includeSelf: true) is not null)
        {
            return;
        }

        for (Visual? node = source; node is not null && !ReferenceEquals(node, RowList); node = node.GetVisualParent())
        {
            if (node is Control { DataContext: SwitcherRow row } && row.IsSelectable)
            {
                _vm.Activate(row);
                e.Handled = true;
                return;
            }
        }
    }
}
