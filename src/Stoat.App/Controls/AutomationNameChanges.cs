using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;

namespace Stoat.App.Controls;

/// <summary>
/// Raises the automation Name-changed event whenever a control's <see cref="AutomationProperties.NameProperty"/>
/// changes. Avalonia's generic peers do not, so without this a screen reader would hear a changed name (a tree row
/// that expands, a tab that becomes unsaved, a <see cref="LiveAnnouncer"/>'s text) only when focus moves to it again;
/// and Windows raises a live-region event only from a Name change on a live element.
/// </summary>
public static class AutomationNameChanges
{
    private static int _installed;

    /// <summary>Hooks every control once per process; later calls do nothing.</summary>
    public static void Install()
    {
        if (Interlocked.Exchange(ref _installed, 1) != 0)
        {
            return;
        }

        AutomationProperties.NameProperty.Changed.AddClassHandler<Control>(static (control, e) =>
        {
            // Only peers that exist: a screen reader that never asked for this element has nothing to update.
            if (ControlAutomationPeer.FromElement(control) is { } peer)
            {
                peer.RaisePropertyChangedEvent(AutomationElementIdentifiers.NameProperty, e.OldValue, e.NewValue);
            }
        });
    }
}
