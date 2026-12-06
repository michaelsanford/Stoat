using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Stoat.App.Views;

/// <summary>
/// The status bar's theme picker: a list in a flyout. Arrow keys preview each theme; Enter, Space or a click keeps the
/// highlighted one; Esc or a click elsewhere goes back to the theme in use when it opened.
/// </summary>
public partial class MainWindow
{
    private Flyout ThemeFlyout => (Flyout)ThemeButton.Flyout!;

    private void WireThemePicker()
    {
        ThemeFlyout.Opened += OnThemeFlyoutOpened;
        ThemeFlyout.Closed += (_, _) => _vm?.EndThemePick();
        ThemeList.AddHandler(KeyDownEvent, OnThemeListKeyDown, RoutingStrategies.Bubble);
        ThemeList.AddHandler(PointerReleasedEvent, OnThemeListReleased, RoutingStrategies.Bubble);
    }

    private void OnThemeFlyoutOpened(object? sender, EventArgs e)
    {
        _vm?.BeginThemePick();
        ThemeList.SelectedItem = _vm?.SelectedTheme;

        // The list exists only once the flyout is shown; focus the current theme's row so the arrows start there.
        Dispatcher.UIThread.Post(() =>
        {
            if (ThemeList.SelectedItem is { } item && ThemeList.ContainerFromItem(item) is { } row)
            {
                row.Focus(NavigationMethod.Tab);
            }
            else
            {
                ThemeList.Focus(NavigationMethod.Tab);
            }
        });
    }

    private void OnThemeListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Space)
        {
            CommitThemePick();
            e.Handled = true;
        }
    }

    private void OnThemeListReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton == MouseButton.Left
            && (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not null)
        {
            CommitThemePick();
        }
    }

    private void CommitThemePick()
    {
        _vm?.CommitThemePick();
        ThemeFlyout.Hide();
    }
}
