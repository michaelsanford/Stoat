using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Stoat.App.ViewModels;

namespace Stoat.App.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();

        // Tunnel, so Esc closes from any field; an open drop-down still closes first.
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Dispatcher.UIThread.Post(() => ThemeBox.Focus(NavigationMethod.Tab), DispatcherPriority.Input);
    }

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None
            && (e.Source as Visual)?.FindAncestorOfType<ComboBox>(includeSelf: true) is not { IsDropDownOpen: true }
            && DataContext is SettingsViewModel vm)
        {
            vm.Close();
            e.Handled = true;
        }
    }
}
