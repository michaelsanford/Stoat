using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Stoat.App.Controls;
using Stoat.App.ViewModels;

namespace Stoat.App.Views;

/// <summary>
/// Keyboard-only paths through the shell: F6 and Shift+F6 cycle the panes (Explorer, Editor, Results, any banner, the
/// status bar), and focus goes back where it came from when the palette or a dialog closes.
/// </summary>
public partial class MainWindow
{
    private static readonly string[] BannerNames = ["CrashNotice", "AuthBanner"];
    private IInputElement? _paletteReturn;
    private IInputElement? _dialogReturn;

    /// <summary>The pane that holds keyboard focus, in F6 order: 0 Explorer, 1 Editor, 2 Results, 3 banners, 4 status bar; -1 elsewhere.</summary>
    internal int FocusedPane => PaneOf(FocusManager?.GetFocusedElement() as Visual);

    /// <summary>Moves focus to the next pane with something focusable in it (<paramref name="step"/> +1 or -1), wrapping.</summary>
    internal void CyclePane(int step)
    {
        if (_vm is null || _vm.IsDialogOpen || _vm.Palette.IsOpen)
        {
            return;
        }

        _vm.Profiles.Close();
        _vm.Queries.Completion.Close();
        const int count = 5;
        var current = FocusedPane;
        var index = current < 0 ? (step > 0 ? -1 : count) : current;
        for (var i = 0; i < count; i++)
        {
            index = (index + step + count) % count;
            if (FocusPane(index))
            {
                return;
            }
        }
    }

    private bool HandlePaneKeys(KeyEventArgs e)
    {
        if (e.Key != Key.F6 || e.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Shift))
        {
            return false;
        }

        CyclePane(e.KeyModifiers == KeyModifiers.Shift ? -1 : 1);
        return true;
    }

    private void OnCyclePaneRequested(object? sender, int step) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() => CyclePane(step), Avalonia.Threading.DispatcherPriority.Input);

    private int PaneOf(Visual? focused)
    {
        if (focused is null)
        {
            return -1;
        }

        if (IsWithin(focused, Explorer))
        {
            return 0;
        }

        if (IsWithin(focused, EditorTabs) || IsWithin(focused, EditorToolbar) || IsWithin(focused, EditorCanvas))
        {
            return 1;
        }

        if (IsWithin(focused, Results))
        {
            return 2;
        }

        if (Banners().Any(b => IsWithin(focused, b)))
        {
            return 3;
        }

        return IsWithin(focused, StatusBar) ? 4 : -1;
    }

    private bool FocusPane(int index)
    {
        switch (index)
        {
            case 0 when _vm is { ShowZeroConfig: true }:
                InlineProfiles.FocusFilter();
                return true;
            case 0 when _vm is { Connections.HasItems: true } && ObjectTree.IsEffectivelyVisible:
                ObjectTree.FocusTree();
                return FocusedPane == 0 || FocusFirst(Explorer);
            case 0:
                return FocusFirst(Explorer);
            case 1 when _vm is { Queries.HasTabs: true }:
                return SqlEditor.TextEditor.TextArea.Focus(NavigationMethod.Tab);
            case 1:
                return FocusFirst(EditorTabs) || FocusFirst(EditorToolbar);
            case 2 when ResultsPane.FindControl<ResultsGrid>("Grid") is { IsEffectivelyVisible: true } grid:
                return grid.Focus(NavigationMethod.Tab);
            case 2:
                return FocusFirst(Results);
            case 3:
                return Banners().Any(FocusFirst);
            case 4:
                return StatusContext.Focus(NavigationMethod.Tab) || FocusFirst(StatusBar);
            default:
                return false;
        }
    }

    /// <summary>Docked banners between the panes and the status bar, found by name so new ones need no code here.</summary>
    private IEnumerable<Control> Banners() =>
        BannerNames
            .Select(name => this.FindControl<Control>(name))
            .OfType<Control>()
            .Where(c => c.IsEffectivelyVisible);

    /// <summary>Focuses the first visible, enabled tab stop under <paramref name="root"/>, as Tab would.</summary>
    private static bool FocusFirst(Control root) =>
        root.IsEffectivelyVisible
        && root.GetVisualDescendants().OfType<InputElement>()
            .FirstOrDefault(c => c.Focusable && c.IsTabStop && c.IsEffectivelyVisible && c.IsEffectivelyEnabled)
            ?.Focus(NavigationMethod.Tab) == true;

    /// <summary>Notes where focus was when the palette opened, so closing it can go back there.</summary>
    private void RememberPaletteReturn() => _paletteReturn = FocusManager?.GetFocusedElement();

    /// <summary>Notes where focus was when a dialog opened.</summary>
    private void RememberDialogReturn()
    {
        if (FocusManager?.GetFocusedElement() is Visual focused && !IsWithin(focused, DialogScrim))
        {
            _dialogReturn = (IInputElement)focused;
        }
    }

    /// <summary>Focuses <paramref name="target"/> if it is still in the window, visible and enabled; clears it either way.</summary>
    private bool Restore(ref IInputElement? target)
    {
        var element = target;
        target = null;
        return element is InputElement { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } input
            && TopLevel.GetTopLevel(input) == this
            && !IsWithin(input, PaletteScrim) && !IsWithin(input, DialogScrim)
            && input.Focus(NavigationMethod.Tab);
    }

    /// <summary>The palette input speaks the highlighted row, since the rows themselves never take focus.</summary>
    private void DescribeHighlightedPaletteRow()
    {
        var name = _vm?.Palette.Highlighted switch
        {
            PaletteCommandRow c => c.AutomationName,
            PaletteObjectRow o => o.AutomationName,
            _ => null,
        };
        AutomationProperties.SetHelpText(PaletteInput, name);
    }
}
