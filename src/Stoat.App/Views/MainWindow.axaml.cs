using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Stoat.App.ViewModels;

namespace Stoat.App.Views;

public partial class MainWindow : Window
{
    private KeyBinding? _paletteBinding;

    public MainWindow()
    {
        InitializeComponent();
    }

    public MainWindow(MainWindowViewModel viewModel)
        : this()
    {
        DataContext = viewModel;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_paletteBinding is not null)
        {
            KeyBindings.Remove(_paletteBinding);
            _paletteBinding = null;
        }

        if (DataContext is MainWindowViewModel vm)
        {
            // Ctrl+K on Windows and Linux, Cmd+K on macOS.
            var modifiers = Application.Current?.PlatformSettings?.HotkeyConfiguration.CommandModifiers ?? KeyModifiers.Control;
            _paletteBinding = new KeyBinding
            {
                Gesture = new KeyGesture(Key.K, modifiers),
                Command = vm.OpenCommandPaletteCommand,
            };
            KeyBindings.Add(_paletteBinding);
        }
    }
}
