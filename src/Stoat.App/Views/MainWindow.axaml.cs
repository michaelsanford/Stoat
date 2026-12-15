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

public partial class MainWindow : Window
{
    private readonly List<KeyBinding> _bindings = [];
    private bool _quitConfirmed;
    private MainWindowViewModel? _vm;

    public MainWindow()
    {
        InitializeComponent();
        // Light dismiss for the profile switcher: a press anywhere outside it closes it.
        AddHandler(PointerPressedEvent, OnPreviewPointerPressed, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        PopupProfiles.CloseRequested += (_, _) => ContextButton.Focus(NavigationMethod.Tab);
        PaletteInput.AddHandler(KeyDownEvent, OnPaletteKeyDown, RoutingStrategies.Tunnel);
        PaletteList.AddHandler(PointerReleasedEvent, OnPaletteRowReleased, RoutingStrategies.Bubble);
        EditorTabItems.AddHandler(PointerReleasedEvent, OnTabReleased, RoutingStrategies.Tunnel);
        EditorTabItems.AddHandler(KeyDownEvent, OnTabStripKeyDown, RoutingStrategies.Bubble);
        ReducedMotion.Attach(this);
        WireThemePicker();
    }

    public MainWindow(MainWindowViewModel viewModel)
        : this()
    {
        DataContext = viewModel;
    }

    /// <summary>
    /// Closing with unsaved tabs asks about each one on the close bar first (Save, Discard, Cancel); the window closes
    /// once all are resolved, and Cancel keeps it open.
    /// </summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (!_quitConfirmed && _vm is not null && !_vm.Queries.BeginQuit())
        {
            e.Cancel = true;
            Dispatcher.UIThread.Post(() => CloseSave.Focus(NavigationMethod.Tab));
        }

        base.OnClosing(e);
    }

    /// <summary>The close bar is the question: Save takes focus, so Enter keeps the work.</summary>
    private void OnCloseConfirmationShown(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(() => CloseSave.Focus(NavigationMethod.Tab), DispatcherPriority.Input);

    private void OnQuitConfirmed(object? sender, EventArgs e)
    {
        _quitConfirmed = true;
        Close();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        foreach (var b in _bindings)
        {
            KeyBindings.Remove(b);
        }

        _bindings.Clear();
        if (_vm is not null)
        {
            _vm.Profiles.PropertyChanged -= OnProfilesChanged;
            _vm.PropertyChanged -= OnViewModelChanged;
            _vm.FocusProfilesRequested -= OnFocusProfilesRequested;
            _vm.Palette.PropertyChanged -= OnPaletteChanged;
            _vm.Execution.PropertyChanged -= OnExecutionChanged;
            _vm.FocusExplorerFilterRequested -= OnFocusFilterRequested;
            _vm.FocusExplorerRequested -= OnFocusExplorerRequested;
            _vm.CyclePaneRequested -= OnCyclePaneRequested;
            _vm.Queries.QuitConfirmed -= OnQuitConfirmed;
            _vm.Queries.CloseConfirmationShown -= OnCloseConfirmationShown;
        }

        _vm = DataContext as MainWindowViewModel;
        if (_vm is null)
        {
            return;
        }

        _vm.Profiles.PropertyChanged += OnProfilesChanged;
        _vm.PropertyChanged += OnViewModelChanged;
        _vm.FocusProfilesRequested += OnFocusProfilesRequested;
        _vm.Palette.PropertyChanged += OnPaletteChanged;
        _vm.Execution.PropertyChanged += OnExecutionChanged;
        _vm.FocusExplorerFilterRequested += OnFocusFilterRequested;
        _vm.FocusExplorerRequested += OnFocusExplorerRequested;
        _vm.CyclePaneRequested += OnCyclePaneRequested;
        _vm.Queries.QuitConfirmed += OnQuitConfirmed;
        _vm.Queries.CloseConfirmationShown += OnCloseConfirmationShown;

        // Ctrl on Windows and Linux, Cmd on macOS.
        var modifiers = Application.Current?.PlatformSettings?.HotkeyConfiguration.CommandModifiers ?? KeyModifiers.Control;
        _bindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.K, modifiers), Command = _vm.OpenCommandPaletteCommand });
        _bindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.OemComma, modifiers), Command = _vm.OpenSettingsCommand });
        _bindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.N, modifiers | KeyModifiers.Shift), Command = _vm.NewConnectionCommand });
        _bindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.T, modifiers), Command = _vm.NewTabCommand });
        _bindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.W, modifiers), Command = _vm.CloseTabCommand });
        _bindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.S, modifiers), Command = _vm.SaveTabCommand });
        _bindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.F, modifiers | KeyModifiers.Shift), Command = _vm.FocusExplorerFilterCommand });
        _bindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.F, KeyModifiers.Shift | KeyModifiers.Alt), Command = _vm.FormatCommand });
        foreach (var b in _bindings)
        {
            KeyBindings.Add(b);
        }
    }

    /// <summary>
    /// Ctrl+Tab and Ctrl+Shift+Tab cycle tabs; they must be caught before focus navigation takes Tab. Ctrl+Enter runs,
    /// Ctrl+Shift+E explains and Esc cancels, caught before the editor turns them into text or closes a popover.
    /// </summary>
    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm is not null && !_vm.IsDialogOpen && !_vm.Palette.IsOpen && (HandleRunKeys(_vm, e) || HandlePaneKeys(e)))
        {
            e.Handled = true;
            return;
        }

        if (_vm is null || _vm.IsDialogOpen || _vm.Palette.IsOpen || e.Key != Key.Tab
            || !e.KeyModifiers.HasFlag(KeyModifiers.Control) || _vm.Queries.Tabs.Count == 0)
        {
            return;
        }

        _vm.Queries.SelectNext(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1);
        e.Handled = true;
    }

    private bool HandleRunKeys(MainWindowViewModel vm, KeyEventArgs e)
    {
        var command = Application.Current?.PlatformSettings?.HotkeyConfiguration.CommandModifiers ?? KeyModifiers.Control;
        var execution = vm.Execution;
        switch (e.Key)
        {
            case Key.Enter when e.KeyModifiers == command && !execution.HasGuard:
                vm.Queries.Completion.Close();
                execution.RunCommand.Execute(null);
                return true;
            case Key.E when e.KeyModifiers == (command | KeyModifiers.Shift) && !execution.HasGuard:
                vm.Queries.Completion.Close();
                execution.ExplainCommand.Execute(null);
                return true;
            case Key.Escape when e.KeyModifiers == KeyModifiers.None && execution.HasGuard:
                execution.Guard!.DismissCommand.Execute(null);
                return true;
            case Key.Escape when e.KeyModifiers == KeyModifiers.None && vm.Queries.IsConfirmingClose && !vm.Queries.Completion.IsOpen
                && (CloseBar.IsKeyboardFocusWithin || SqlEditor.IsKeyboardFocusWithin):
                vm.Queries.CancelCloseCommand.Execute(null);
                return true;
            case Key.Escape when e.KeyModifiers == KeyModifiers.None && execution.CanCancel && !vm.Queries.Completion.IsOpen:
                execution.CancelCommand.Execute(null);
                return true;
            case Key.Enter when e.KeyModifiers == KeyModifiers.None
                && execution.Guard is { CanConfirm: true } guard
                && (e.Source as Visual)?.FindAncestorOfType<TextBox>(includeSelf: true) == GuardInput:
                guard.ConfirmCommand.Execute(null);
                return true;
            default:
                return false;
        }
    }

    private void OnExecutionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ExecutionViewModel.HasGuard) && _vm?.Execution.HasGuard == true)
        {
            Dispatcher.UIThread.Post(() => GuardInput.Focus(), DispatcherPriority.Input);
        }
    }

    private void OnPaletteChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CommandPaletteViewModel.Highlighted))
        {
            DescribeHighlightedPaletteRow();
        }

        if (e.PropertyName != nameof(CommandPaletteViewModel.IsOpen) || _vm is null)
        {
            return;
        }

        if (_vm.Palette.IsOpen)
        {
            RememberPaletteReturn();
            Dispatcher.UIThread.Post(() =>
            {
                PaletteInput.Focus(NavigationMethod.Tab);
                PaletteInput.CaretIndex = PaletteInput.Text?.Length ?? 0;
            }, DispatcherPriority.Input);
        }
        else if (!Restore(ref _paletteReturn) && _vm.Queries.Selected is { } tab)
        {
            tab.RequestFocus();
        }
    }

    private void OnPaletteKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm is null)
        {
            return;
        }

        var palette = _vm.Palette;
        switch (e.Key)
        {
            case Key.Down:
                palette.Move(1);
                break;
            case Key.Up:
                palette.Move(-1);
                break;
            case Key.PageDown:
                palette.Move(8);
                break;
            case Key.PageUp:
                palette.Move(-8);
                break;
            case Key.Enter:
                palette.Activate();
                break;
            case Key.Escape:
                palette.Escape();
                break;
            default:
                return;
        }

        e.Handled = true;
        if (palette.Highlighted is { } row && PaletteList.ContainerFromItem(row) is { } container)
        {
            container.BringIntoView();
        }
    }

    private void OnPaletteRowReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton == MouseButton.Left && e.Source is StyledElement { DataContext: PaletteRow row })
        {
            _vm?.Palette.Activate(row);
            e.Handled = true;
        }
    }

    /// <summary>Middle-click closes a tab.</summary>
    private void OnTabReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton == MouseButton.Middle && e.Source is StyledElement { DataContext: QueryTabViewModel tab })
        {
            _vm?.Queries.Close(tab);
            e.Handled = true;
        }
    }

    /// <summary>Left and Right move between tabs while the strip has focus.</summary>
    private void OnTabStripKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm is null || e.KeyModifiers != KeyModifiers.None || e.Key is not (Key.Left or Key.Right))
        {
            return;
        }

        _vm.Queries.SelectNext(e.Key == Key.Right ? 1 : -1);
        e.Handled = true;
        Dispatcher.UIThread.Post(() =>
        {
            if (_vm.Queries.Selected is { } tab && EditorTabItems.ContainerFromItem(tab) is { } container)
            {
                container.GetVisualDescendants().OfType<Button>().FirstOrDefault()?.Focus(NavigationMethod.Directional);
            }
        }, DispatcherPriority.Input);
    }

    private void OnFocusFilterRequested(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(() => FilterBox.Focus(NavigationMethod.Tab), DispatcherPriority.Input);

    private void OnFocusExplorerRequested(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(ObjectTree.FocusTree, DispatcherPriority.Input);

    private void OnFocusProfilesRequested(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(InlineProfiles.FocusFilter, DispatcherPriority.Input);

    private void OnProfilesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProfileSwitcherViewModel.IsOpen) && _vm?.IsSwitcherPopupOpen == true)
        {
            Dispatcher.UIThread.Post(PopupProfiles.FocusFilter, DispatcherPriority.Input);
        }
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.IsDialogOpen) && _vm?.IsDialogOpen == true)
        {
            RememberDialogReturn();
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.IsDialogOpen) && _vm?.IsDialogOpen == false)
        {
            // Return focus where it was before the dialog, or to the shell.
            Dispatcher.UIThread.Post(() =>
            {
                if (!Restore(ref _dialogReturn))
                {
                    ContextButton.Focus(NavigationMethod.Tab);
                }
            }, DispatcherPriority.Input);
        }
    }

    private void OnPreviewPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is not Visual source)
        {
            return;
        }

        // Light dismiss for the palette: a press on the scrim outside it.
        if (_vm?.Palette.IsOpen == true && !IsWithin(source, PalettePanel))
        {
            _vm.Palette.Close();
            e.Handled = true;
            return;
        }

        if (_vm?.IsSwitcherPopupOpen != true)
        {
            return;
        }

        if (!IsWithin(source, ProfilePopup) && !IsWithin(source, ContextButton))
        {
            _vm.Profiles.Close();
        }
    }

    private static bool IsWithin(Visual source, Visual container) =>
        ReferenceEquals(source, container) || source.GetVisualAncestors().Any(a => ReferenceEquals(a, container));
}
