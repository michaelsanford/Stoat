using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Stoat.App.ViewModels;

namespace Stoat.App.Views;

public partial class MainWindow : Window
{
    private readonly List<KeyBinding> _bindings = [];
    private MainWindowViewModel? _vm;

    public MainWindow()
    {
        InitializeComponent();
        // Light dismiss for the profile switcher: a press anywhere outside it closes it.
        AddHandler(PointerPressedEvent, OnPreviewPointerPressed, RoutingStrategies.Tunnel);
        PopupProfiles.CloseRequested += (_, _) => ContextButton.Focus(NavigationMethod.Tab);
    }

    public MainWindow(MainWindowViewModel viewModel)
        : this()
    {
        DataContext = viewModel;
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
        }

        _vm = DataContext as MainWindowViewModel;
        if (_vm is null)
        {
            return;
        }

        _vm.Profiles.PropertyChanged += OnProfilesChanged;
        _vm.PropertyChanged += OnViewModelChanged;
        _vm.FocusProfilesRequested += OnFocusProfilesRequested;

        // Ctrl on Windows and Linux, Cmd on macOS.
        var modifiers = Application.Current?.PlatformSettings?.HotkeyConfiguration.CommandModifiers ?? KeyModifiers.Control;
        _bindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.K, modifiers), Command = _vm.OpenCommandPaletteCommand });
        _bindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.N, modifiers | KeyModifiers.Shift), Command = _vm.NewConnectionCommand });
        foreach (var b in _bindings)
        {
            KeyBindings.Add(b);
        }
    }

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
        if (e.PropertyName == nameof(MainWindowViewModel.IsDialogOpen) && _vm?.IsDialogOpen == false)
        {
            // Return focus to the shell when the dialog closes.
            Dispatcher.UIThread.Post(() => ContextButton.Focus(NavigationMethod.Tab), DispatcherPriority.Input);
        }
    }

    private void OnPreviewPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_vm?.IsSwitcherPopupOpen != true || e.Source is not Visual source)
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
