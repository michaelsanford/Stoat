using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Stoat.App.Services;
using Stoat.App.Tests.Fakes;
using Stoat.App.Themes;
using Stoat.App.ViewModels;
using Stoat.App.Views;
using Stoat.Core.Auth;
using Stoat.Core.Connections;
using static Stoat.App.Tests.UiTestHelpers;

namespace Stoat.App.Tests;

/// <summary>Headless checks of keyboard behaviour and layout in the real window.</summary>
public sealed class ShellInteractionTests
{
    private static RawInputModifiers Command =>
        (Application.Current!.PlatformSettings?.HotkeyConfiguration.CommandModifiers ?? KeyModifiers.Control) == KeyModifiers.Meta
            ? RawInputModifiers.Meta
            : RawInputModifiers.Control;

    [AvaloniaFact]
    public void Dialog_opens_with_the_new_connection_shortcut_and_closes_with_escape()
    {
        var (window, harness) = ShowHarness(StoatThemes.Default);
        using (harness)
        {
            try
            {
                var vm = harness.Main;
                window.KeyPressQwerty(PhysicalKey.N, Command | RawInputModifiers.Shift);
                PumpUntil(() => vm.IsDialogOpen);

                var scrim = Find<Border>(window, "DialogScrim");
                Assert.True(scrim.IsEffectivelyVisible);
                Assert.Equal(TokenColour(StoatThemes.Default, "ScrimBrush"), BrushColour(scrim.Background));
                var frame = window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "DialogFrame");
                Assert.Equal(TokenColour(StoatThemes.Default, "SurfaceElevatedBrush"), BrushColour(frame.Background));
                Assert.Equal(TokenColour(StoatThemes.Default, "BorderDefaultBrush"), BrushColour(frame.BorderBrush));
                Assert.Equal(CurrentApp.FindResource("RadiusMd"), frame.CornerRadius);
                Assert.False(Find<Grid>(window, "Shell").IsHitTestVisible);

                // Focus starts in the name field, inside the dialog.
                PumpUntil(() => window.FocusManager?.GetFocusedElement() is TextBox { Name: "NameBox" });

                window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                PumpUntil(() => !vm.IsDialogOpen);
                Assert.False(scrim.IsVisible);
                Assert.True(Find<Grid>(window, "Shell").IsHitTestVisible);
                Assert.Equal(0, harness.Store.SaveCount);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Command_enter_saves_the_dialog()
    {
        var (window, harness) = ShowHarness(StoatThemes.Default);
        using (harness)
        {
            try
            {
                var vm = harness.Main;
                vm.Profiles.SelectProfile(harness.Aws.Current.Find("acme-prod")!);
                Pump(vm.Profiles.ClusterLoadTask);
                vm.NewConnection();
                PumpUntil(() => window.FocusManager?.GetFocusedElement() is TextBox { Name: "NameBox" });

                window.KeyPressQwerty(PhysicalKey.Enter, Command);
                PumpUntil(() => !vm.IsDialogOpen);
                Pump(vm.DialogTask);

                Assert.Equal(Sample.OrdersProd.Id, Assert.Single(harness.Store.Saved).ClusterId);
                Assert.True(Find<Control>(window, "ConnectionsPane").IsEffectivelyVisible);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Validation_errors_mark_the_field_for_assistive_technology()
    {
        var (window, harness) = ShowHarness(StoatThemes.Default, h =>
            h.Validator.Rule = (_, _) => [new FieldError(ConnectionFields.Region, "Not a valid AWS region code")]);
        using (harness)
        {
            try
            {
                harness.Main.NewConnection();
                PumpUntil(() => harness.Main.IsDialogOpen);
                harness.Main.Dialog!.Save();
                Dispatcher.UIThread.RunJobs();

                var region = window.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "RegionBox");
                Assert.Contains("invalid", region.Classes);
                Assert.Equal("Not a valid AWS region code", AutomationProperties.GetHelpText(region));
                var error = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "RegionErrorText");
                Assert.True(error.IsEffectivelyVisible);
                Assert.Equal(TokenColour(StoatThemes.Default, "StatusErrorBrush"), BrushColour(error.Foreground));
                PumpUntil(() => ReferenceEquals(window.FocusManager?.GetFocusedElement(), region));
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Banner_docks_full_width_directly_above_the_status_bar()
    {
        var (window, harness) = ShowHarness(StoatThemes.Default, h => h.Store.Saved.Add(Sample.Connection("orders-prod", EnvironmentKind.Prod)));
        using (harness)
        {
            try
            {
                var vm = harness.Main;
                var banner = Find<AuthBannerView>(window, "AuthBanner");
                Assert.False(banner.IsVisible);

                vm.Connections.Activate(vm.Connections.Items[0]);
                harness.Sessions.Last!.Set(new TokenStatus(TokenState.Expiring, Sample.Now.AddMinutes(2), null));
                PumpUntil(() => banner.IsVisible);

                var status = Find<Border>(window, "StatusBar");
                var editor = Find<Panel>(window, "EditorCanvas");
                var bannerBox = banner.Bounds;
                var statusTop = status.TranslatePoint(default, window)!.Value.Y;
                var bannerTop = banner.TranslatePoint(default, window)!.Value.Y;
                var editorBottom = editor.TranslatePoint(new Point(0, editor.Bounds.Height), window)!.Value.Y;

                Assert.Equal(window.Bounds.Width, bannerBox.Width);
                Assert.Equal(statusTop, bannerTop + bannerBox.Height, 0.5);
                Assert.True(editorBottom <= bannerTop, "The banner must never cover the editor.");
                Assert.Equal("Token expires in 2:00", Find<TextBlock>(banner, "BannerLeadText").Text);

                // Clearing the state hides it again without tearing the shell down.
                harness.Sessions.Last!.Set(new TokenStatus(TokenState.Valid, Sample.Now.AddMinutes(15), null));
                PumpUntil(() => !banner.IsVisible);
                Assert.True(Find<Control>(window, "EditorTabs").IsEffectivelyVisible);
                Assert.Equal("Token 15:00", Find<TextBlock>(window, "TokenText").Text);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Profile_switcher_opens_from_its_trigger_and_follows_the_keyboard()
    {
        var (window, harness) = ShowHarness(StoatThemes.Default, h => h.Store.Saved.Add(Sample.Connection("orders-prod", EnvironmentKind.Prod)));
        using (harness)
        {
            try
            {
                var vm = harness.Main;
                var popup = Find<Border>(window, "ProfilePopup");
                Assert.False(popup.IsVisible);

                Find<Button>(window, "ContextButton").Command!.Execute(null);
                PumpUntil(() => popup.IsVisible);
                PumpUntil(() => window.FocusManager?.GetFocusedElement() is TextBox { Name: "ProfileFilter" });
                Assert.Equal(TokenColour(StoatThemes.Default, "SurfaceElevatedBrush"), BrushColour(popup.Background));

                // Typing filters; Down then Enter expands the match and lists its clusters.
                window.KeyTextInput("acme-p");
                PumpUntil(() => vm.Profiles.Rows.OfType<ProfileRow>().Count() == 1);
                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                Pump(vm.Profiles.ClusterLoadTask);
                Assert.Single(vm.Profiles.Rows.OfType<ClusterRow>());

                window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
                Dispatcher.UIThread.RunJobs();
                Assert.IsType<ClusterRow>(vm.Profiles.Highlighted);

                // Enter on the saved cluster activates its connection and closes the popover.
                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                PumpUntil(() => !popup.IsVisible);
                Assert.True(vm.Connections.Items[0].IsActive);

                // Esc closes without choosing.
                vm.Profiles.Open();
                PumpUntil(() => window.FocusManager?.GetFocusedElement() is TextBox { Name: "ProfileFilter" });
                window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                PumpUntil(() => !popup.IsVisible);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Zero_config_shows_discovered_profiles_in_the_explorer()
    {
        var (window, harness) = ShowHarness(StoatThemes.Default);
        using (harness)
        {
            try
            {
                Assert.True(Find<Control>(window, "ZeroConfig").IsEffectivelyVisible);
                Assert.False(Find<Control>(window, "ConnectionsPane").IsEffectivelyVisible);
                var inline = Find<ProfileListView>(window, "InlineProfiles");
                var names = inline.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
                Assert.Contains("acme-prod", names);
                Assert.Contains("KEYS", names);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Zero_config_trigger_moves_to_the_inline_list_without_a_popover()
    {
        var (window, harness) = ShowHarness(StoatThemes.Default);
        using (harness)
        {
            try
            {
                Find<Button>(window, "ContextButton").Command!.Execute(null);
                var inline = Find<ProfileListView>(window, "InlineProfiles");
                PumpUntil(() => window.FocusManager?.GetFocusedElement() is TextBox t && t.FindAncestorOfType<ProfileListView>() == inline);
                Assert.False(Find<Border>(window, "ProfilePopup").IsVisible);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Long_switcher_messages_wrap_inside_the_explorer()
    {
        var detail = "AccessDeniedException: User arn:aws:sts::111122223333:assumed-role/DSQLReadOnly/someone "
            + "is not authorized to perform dsql:ListClusters on resource arn:aws:dsql:us-east-1:111122223333:cluster/*";
        var (window, harness) = ShowHarness(StoatThemes.Default, h =>
            h.Catalog.Failures["acme-prod/us-east-1"] = new AuthException(AuthFailureKind.AccessDenied, "AccessDeniedException", detail));
        using (harness)
        {
            try
            {
                var vm = harness.Main;
                vm.Profiles.SelectProfile(harness.Aws.Current.Find("acme-prod")!);
                Pump(vm.Profiles.ClusterLoadTask);
                Dispatcher.UIThread.RunJobs();

                var inline = Find<ProfileListView>(window, "InlineProfiles");
                var text = inline.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text?.StartsWith("AccessDeniedException", StringComparison.Ordinal) == true);
                var explorer = Find<Border>(window, "Explorer");
                var right = text.TranslatePoint(new Point(text.Bounds.Width, 0), explorer)!.Value.X;
                Assert.True(right <= explorer.Bounds.Width, $"Message runs to {right}px in a {explorer.Bounds.Width}px explorer.");
                Assert.True(text.Bounds.Height > 2 * text.FontSize * 1.2, "The message should wrap onto several lines.");
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Profile_rows_have_a_named_hide_button_that_hides_the_profile()
    {
        var (window, harness) = ShowHarness(StoatThemes.Default);
        using (harness)
        {
            try
            {
                var inline = Find<ProfileListView>(window, "InlineProfiles");
                var hide = inline.GetVisualDescendants().OfType<Button>()
                    .Single(b => AutomationProperties.GetName(b) == "Hide batch from the profile list");
                hide.Command!.Execute(hide.CommandParameter);
                Dispatcher.UIThread.RunJobs();

                Assert.DoesNotContain("batch", harness.Main.Profiles.Rows.OfType<ProfileRow>().Select(r => r.Name));
                Assert.Contains(
                    inline.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text),
                    t => t == "Show hidden profiles (1)");
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Every_button_has_an_automation_name()
    {
        var (window, harness) = ShowHarness(StoatThemes.Default, h => h.Store.Saved.Add(Sample.Connection("orders-prod", EnvironmentKind.Prod)));
        using (harness)
        {
            try
            {
                harness.Main.Connections.Activate(harness.Main.Connections.Items[0]);
                harness.Sessions.Last!.Set(new TokenStatus(TokenState.SsoExpired, null, null));
                harness.Main.NewConnection();
                PumpUntil(() => harness.Main.IsDialogOpen);

                var unnamed = window.GetVisualDescendants()
                    .OfType<Control>()
                    .Where(c => c is Button or TextBox or ComboBox or CheckBox or RadioButton)
                    .Where(c => c.IsEffectivelyVisible && string.IsNullOrWhiteSpace(AutomationProperties.GetName(c)) && c.TemplatedParent is null)
                    .Where(c => !(c is Button { Content: string s } && s.Length > 0))
                    .Select(c => $"{c.GetType().Name} {c.Name}")
                    .ToList();
                Assert.True(unnamed.Count == 0, string.Join(", ", unnamed));
            }
            finally
            {
                window.Close();
            }
        }
    }
}
