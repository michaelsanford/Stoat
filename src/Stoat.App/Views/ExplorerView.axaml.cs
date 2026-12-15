using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Stoat.App.ViewModels;

namespace Stoat.App.Views;

public partial class ExplorerView : UserControl
{
    private ExplorerViewModel? _vm;

    public ExplorerView()
    {
        InitializeComponent();
        // Tunnel, so the tree model gets the keys before the ListBox's own selection handling.
        TreeList.AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        TreeList.DoubleTapped += OnDoubleTapped;
    }

    /// <summary>Puts keyboard focus on the selected row (or the first one).</summary>
    public void FocusTree()
    {
        if (_vm is null)
        {
            return;
        }

        if (_vm.Selected is null)
        {
            _vm.SelectFirst();
        }

        FocusSelected();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnViewModelChanged;
            _vm.Rows.CollectionChanged -= OnRowsChanged;
        }

        _vm = DataContext as ExplorerViewModel;
        if (_vm is not null)
        {
            _vm.PropertyChanged += OnViewModelChanged;
            _vm.Rows.CollectionChanged += OnRowsChanged;
        }
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ExplorerViewModel.Selected) && _vm?.Selected is { } row)
        {
            TreeList.ScrollIntoView(row);
            if (TreeList.IsKeyboardFocusWithin)
            {
                FocusSelected();
            }
        }
    }

    private void OnRowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // A rebuild replaces the containers, which can drop the focused row; restore focus only when focus was inside the explorer tree.
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual;
        if (TreeList.IsKeyboardFocusWithin || (focused is { DataContext: ExplorerRow } && !focused.IsAttachedToVisualTree()))
        {
            Dispatcher.UIThread.Post(FocusSelected, DispatcherPriority.Loaded);
        }
    }

    private void FocusSelected()
    {
        if (_vm?.Selected is not { } row)
        {
            return;
        }

        TreeList.ScrollIntoView(row);
        if (TreeList.ContainerFromItem(row) is Control container)
        {
            container.Focus(NavigationMethod.Directional);
        }
        else
        {
            // Not realised yet (just rebuilt or scrolled): focus the list now and the row once laid out.
            TreeList.Focus(NavigationMethod.Directional);
            Dispatcher.UIThread.Post(
                () =>
                {
                    if (_vm?.Selected is { } again && TreeList.ContainerFromItem(again) is Control later)
                    {
                        later.Focus(NavigationMethod.Directional);
                    }
                },
                DispatcherPriority.Loaded);
        }
    }

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm is null || e.Source is Button or TextBox
            || e.Source is Visual v && v.FindAncestorOfType<SelectableTextBlock>(includeSelf: true) is not null)
        {
            return;
        }

        if (e is { Key: Key.Enter, KeyModifiers: KeyModifiers.Shift })
        {
            e.Handled = _vm.ToggleSelectedDetails();
            return;
        }

        if (e.KeyModifiers != KeyModifiers.None)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Down:
                _vm.MoveSelection(1);
                break;
            case Key.Up:
                _vm.MoveSelection(-1);
                break;
            case Key.Right:
                _vm.ExpandOrEnter();
                break;
            case Key.Left:
                _vm.CollapseOrParent();
                break;
            case Key.Home:
                _vm.SelectFirst();
                break;
            case Key.End:
                _vm.SelectLast();
                break;
            case Key.Enter:
                _vm.Activate(null);
                break;
            case Key.Delete:
                if (!_vm.DeleteSelected())
                {
                    return;
                }

                break;
            case Key.F2:
                if (!_vm.EditSelected())
                {
                    return;
                }

                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private void OnDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_vm is null || e.Source is not Visual source || source.FindAncestorOfType<Button>(includeSelf: true) is not null)
        {
            return;
        }

        if (source.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { DataContext: ExplorerRow row })
        {
            _vm.Activate(row);
            e.Handled = true;
        }
    }
}
