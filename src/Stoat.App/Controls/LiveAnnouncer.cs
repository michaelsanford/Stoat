using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;

namespace Stoat.App.Controls;

/// <summary>
/// A polite live region with no size and nothing drawn: screen readers hear <see cref="Text"/> each time it changes,
/// and only then. Bind it to a view-model announcement that changes on meaningful state changes, never to text that
/// ticks (an elapsed time, a countdown). To say the same text again, set it to empty first (see the view models'
/// <c>Announce</c> helpers).
/// </summary>
public sealed class LiveAnnouncer : Control
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<LiveAnnouncer, string?>(nameof(Text));

    static LiveAnnouncer()
    {
        FocusableProperty.OverrideDefaultValue<LiveAnnouncer>(false);
        IsHitTestVisibleProperty.OverrideDefaultValue<LiveAnnouncer>(false);
        AutomationProperties.LiveSettingProperty.OverrideDefaultValue<LiveAnnouncer>(AutomationLiveSetting.Polite);
        TextProperty.Changed.AddClassHandler<LiveAnnouncer>(static (a, e) =>
            AutomationProperties.SetName(a, e.NewValue as string ?? string.Empty));
    }

    /// <summary>What is announced; the element's automation name follows it.</summary>
    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) => default;

    protected override AutomationPeer OnCreateAutomationPeer() => new LiveAnnouncerAutomationPeer(this);

    // Create the peer up front, so the Name change (raised by AutomationNameChanges) has a peer to come from even if no
    // screen reader has walked to this element yet.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AutomationNameChanges.Install();
        _ = ControlAutomationPeer.CreatePeerForElement(this);
    }

    private sealed class LiveAnnouncerAutomationPeer(LiveAnnouncer owner) : ControlAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Text;

        protected override string GetClassNameCore() => nameof(LiveAnnouncer);

        protected override bool IsContentElementCore() => true;

        protected override bool IsControlElementCore() => true;
    }
}
