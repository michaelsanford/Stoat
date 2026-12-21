using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Stoat.App.Controls;
using Stoat.App.Services;
using Stoat.App.Tests.Fakes;
using Stoat.App.Themes;
using Stoat.App.ViewModels;
using Stoat.App.Views;
using static Stoat.App.Tests.UiTestHelpers;

namespace Stoat.App.Tests;

/// <summary>Keyboard-only use, focus rings, screen-reader names and reduced motion across the shell.</summary>
public sealed class AccessibilityTests
{
    [AvaloniaFact]
    public void Keyboard_focus_draws_a_2px_border_focus_ring_and_a_click_does_not()
    {
        var (window, harness) = ShowPopulated();
        using (harness)
        {
            try
            {
                var focusBrush = TokenColour(StoatThemes.Default, "BorderFocusBrush");

                // Buttons, a text box, a tree row, a tab strip item: each shows the ring when reached by keyboard.
                foreach (var control in new Control[]
                {
                    Find<Button>(window, "NewConnectionButton"),
                    Find<TextBox>(window, "FilterBox"),
                    TreeItems(window).First(),
                    Find<TabStrip>(window, "ResultsTabs").ContainerFromIndex(0)!,
                    Find<Button>(window, "RunButton"),
                    Find<GridSplitter>(window, "ResultsDivider"),
                    Find<StackPanel>(window, "StatusContext"),
                })
                {
                    Assert.True(control.Focus(NavigationMethod.Tab), $"{control.GetType().Name} {control.Name} took no focus");
                    PumpUntil(() => true);
                    var ring = FocusRing(control);
                    Assert.True(ring is not null, $"{control.GetType().Name} {control.Name} has no focus ring");
                    Assert.Equal(new Thickness(2), ring.BorderThickness);
                    Assert.Equal(focusBrush, BrushColour(ring.BorderBrush));
                }

                // The editor's text area takes focus with the ring inside it.
                var area = Find<SqlEditorView>(window, "SqlEditor").TextEditor.TextArea;
                area.Focus(NavigationMethod.Tab);
                PumpUntil(() => true);
                Assert.NotNull(FocusRing(area));

                // A pointer press focuses without a ring.
                var filter = Find<TextBox>(window, "FilterBox");
                var centre = filter.TranslatePoint(new Point(filter.Bounds.Width / 2, filter.Bounds.Height / 2), window)!.Value;
                window.MouseDown(centre, MouseButton.Left);
                window.MouseUp(centre, MouseButton.Left);
                PumpUntil(() => filter.IsFocused);
                Assert.Null(FocusRing(filter));
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Tab_from_the_window_start_reaches_controls_that_all_show_the_ring()
    {
        var (window, harness) = ShowPopulated();
        using (harness)
        {
            try
            {
                Find<Button>(window, "ContextButton").Focus(NavigationMethod.Tab);
                var seen = new List<Control>();
                for (var i = 0; i < 12; i++)
                {
                    window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
                    PumpUntil(() => true);
                    var focused = Assert.IsType<Control>(window.FocusManager!.GetFocusedElement(), exactMatch: false);
                    seen.Add(focused);
                    if (focused is not ResultsGrid)
                    {
                        Assert.True(FocusRing(focused) is not null, $"Tab stop {i + 1} ({focused.GetType().Name} {focused.Name}) has no ring");
                    }
                }

                Assert.Contains(seen, c => c is TextBox);
                Assert.Contains(seen, c => c is ListBoxItem);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void F6_and_shift_F6_cycle_explorer_editor_results_and_status_bar()
    {
        var (window, harness) = ShowPopulated();
        using (harness)
        {
            try
            {
                var area = Find<SqlEditorView>(window, "SqlEditor").TextEditor.TextArea;
                area.Focus(NavigationMethod.Tab);
                PumpUntil(() => window.FocusedPane == 1);

                window.KeyPressQwerty(PhysicalKey.F6, RawInputModifiers.None);
                var grid = Find<ResultsGrid>(Find<ResultsPaneView>(window, "ResultsPane"), "Grid");
                PumpUntil(() => grid.IsFocused);
                Assert.True(grid.ShowsFocusRing);

                window.KeyPressQwerty(PhysicalKey.F6, RawInputModifiers.None);
                if (window.FocusedPane == 3)
                {
                    window.KeyPressQwerty(PhysicalKey.F6, RawInputModifiers.None);
                }

                PumpUntil(() => Find<StackPanel>(window, "StatusContext").IsFocused);

                window.KeyPressQwerty(PhysicalKey.F6, RawInputModifiers.None);
                PumpUntil(() => window.FocusedPane == 0);
                Assert.IsType<ListBoxItem>(window.FocusManager!.GetFocusedElement());

                window.KeyPressQwerty(PhysicalKey.F6, RawInputModifiers.None);
                PumpUntil(() => area.IsFocused);

                window.KeyPressQwerty(PhysicalKey.F6, RawInputModifiers.Shift);
                PumpUntil(() => window.FocusedPane == 0);

                // Listed in the palette with its key, and runnable from there.
                harness.Main.OpenCommandPaletteCommand.Execute(null);
                harness.Main.Palette.Query = "next pane";
                var row = Assert.IsType<PaletteCommandRow>(harness.Main.Palette.Highlighted);
                Assert.Equal("F6", row.Keys);
                Assert.Equal("Next pane, F6", AutomationProperties.GetHelpText(Find<TextBox>(window, "PaletteInput")));
                harness.Main.Palette.Activate();
                PumpUntil(() => area.IsFocused);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Closing_the_palette_returns_focus_where_it_came_from()
    {
        var (window, harness) = ShowPopulated();
        using (harness)
        {
            try
            {
                var filter = Find<TextBox>(window, "FilterBox");
                filter.Focus(NavigationMethod.Tab);
                window.KeyPressQwerty(PhysicalKey.K, CommandKey);
                var input = Find<TextBox>(window, "PaletteInput");
                PumpUntil(() => input.IsFocused);

                window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                PumpUntil(() => filter.IsFocused);
                Assert.False(harness.Main.Palette.IsOpen);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Every_focusable_control_has_an_accessible_name()
    {
        var (window, harness) = ShowPopulated();
        using (harness)
        {
            try
            {
                Assert.True(Focusables(window).Count() > 20, "The populated shell should have many tab stops to check.");
                var missing = Unnamed(window).ToList();

                // The other results tabs and the history list.
                harness.Main.ResultsTabIndex = 1;
                PumpUntil(() => true);
                missing.AddRange(Unnamed(window));
                harness.Main.ResultsTabIndex = 3;
                PumpUntil(() => true);
                missing.AddRange(Unnamed(window));
                harness.Main.ResultsTabIndex = 0;

                // The palette over the shell.
                harness.Main.OpenCommandPaletteCommand.Execute(null);
                PumpUntil(() => Find<TextBox>(window, "PaletteInput").IsFocused);
                missing.AddRange(Unnamed(Find<Border>(window, "PaletteScrim")));
                harness.Main.Palette.Close();

                // The connection form (DSQL and Local PostgreSQL).
                harness.Main.NewConnectionCommand.Execute(null);
                PumpUntil(() => harness.Main.IsDialogOpen);
                PumpUntil(() => true);
                missing.AddRange(Unnamed(Find<Border>(window, "DialogScrim")));
                harness.Main.Dialog!.IsLocalPostgres = true;
                PumpUntil(() => harness.Main.Dialog.IsLocalPostgres);
                missing.AddRange(Unnamed(Find<Border>(window, "DialogScrim")));
                harness.Main.Dialog!.Cancel();
                PumpUntil(() => !harness.Main.IsDialogOpen);

                // Settings, and the crash banner after a crash.
                harness.Main.OpenSettingsCommand.Execute(null);
                PumpUntil(() => harness.Main.IsSettingsOpen);
                PumpUntil(() => true);
                missing.AddRange(Unnamed(Find<Border>(window, "DialogScrim")));
                harness.Main.SettingsDialog!.Close();
                PumpUntil(() => !harness.Main.IsDialogOpen);
                harness.Crashes.Add();
                Pump(harness.Main.Crash.LoadAsync());
                var crash = Find<Control>(window, "CrashNotice");
                PumpUntil(() => crash.IsEffectivelyVisible);
                missing.AddRange(Unnamed(crash));

                Assert.True(missing.Count == 0, "Focusable controls without an accessible name:\n" + string.Join('\n', missing.Distinct()));
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Dialog_buttons_have_access_keys_that_never_collide()
    {
        var (window, harness) = ShowPopulated();
        using (harness)
        {
            try
            {
                harness.Main.NewConnectionCommand.Execute(null);
                PumpUntil(() => harness.Main.IsDialogOpen);
                PumpUntil(() => true);
                var keys = AccessKeys(window).ToList();
                Assert.Contains("Test connection", keys.Select(k => k.Text));
                Assert.Contains("Save", keys.Select(k => k.Text));
                harness.Main.Dialog!.Cancel();
                PumpUntil(() => !harness.Main.IsDialogOpen);

                harness.Main.OpenSettingsCommand.Execute(null);
                PumpUntil(() => harness.Main.IsSettingsOpen);
                PumpUntil(() => true);
                keys = [.. AccessKeys(window)];
                Assert.Contains("Done", keys.Select(k => k.Text));

                var duplicates = keys.GroupBy(k => k.Key).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
                Assert.True(duplicates.Count == 0, "Access keys used twice: " + string.Join(", ", duplicates));
                harness.Main.SettingsDialog!.Close();
            }
            finally
            {
                window.Close();
            }
        }
    }

    /// <summary>Every underscore mnemonic in the window, as (key, label without the underscore).</summary>
    internal static IEnumerable<(char Key, string Text)> AccessKeys(Window window)
    {
        foreach (var access in window.GetVisualDescendants().OfType<AccessText>())
        {
            var text = access.Text ?? string.Empty;
            var at = text.IndexOf('_', StringComparison.Ordinal);
            if (at >= 0 && at < text.Length - 1)
            {
                yield return (char.ToUpperInvariant(text[at + 1]), text.Remove(at, 1));
            }
        }
    }

    [AvaloniaFact]
    public void Explorer_rows_speak_their_kind_name_estimate_state_and_level()
    {
        var (window, harness) = ExplorerViewTests.ShowTree();
        using (harness)
        {
            try
            {
                ExplorerViewTests.OpenOrders(harness);
                PumpUntil(() => TreeItems(window).Any(i => i.DataContext is TableRow { Name: "orders" }));
                var orders = TreeItems(window).Single(i => i.DataContext is TableRow { Name: "orders" });
                Assert.Equal("Table sales.orders, about 62,410 rows, expanded, level 3. Enter opens it in a new tab", Name(orders));
                var sales = TreeItems(window).Single(i => i.DataContext is SchemaRow { Name: "sales" });
                Assert.StartsWith("Schema sales, ", Name(sales), StringComparison.Ordinal);
                Assert.EndsWith(", expanded, level 2", Name(sales), StringComparison.Ordinal);
                var column = TreeItems(window).First(i => i.DataContext is ColumnRow);
                Assert.EndsWith(", level 4", Name(column), StringComparison.Ordinal);
                Assert.DoesNotContain("expanded", Name(column), StringComparison.Ordinal);

                harness.Main.Explorer.Collapse((TableRow)orders.DataContext!);
                PumpUntil(() => !TreeItems(window).Any(i => i.DataContext is ColumnRow));
                orders = TreeItems(window).Single(i => i.DataContext is TableRow { Name: "orders" });
                Assert.Equal("Table sales.orders, about 62,410 rows, collapsed, level 3. Enter opens it in a new tab", Name(orders));
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Results_grid_peer_names_the_grid_and_reads_the_selected_cell()
    {
        var (window, harness) = ShowPopulated();
        using (harness)
        {
            try
            {
                var grid = Find<ResultsGrid>(Find<ResultsPaneView>(window, "ResultsPane"), "Grid");
                var peer = ControlAutomationPeer.CreatePeerForElement(grid);
                // Narrator reads a custom control's name, not its value, so the name carries what is spoken.
                Assert.Equal("Results, 3 rows, 7 columns", peer.GetName());
                Assert.Equal(AutomationLiveSetting.Polite, peer.GetLiveSetting());
                var names = new List<object?>();
                peer.PropertyChanged += (_, e) =>
                {
                    if (e.Property == AutomationElementIdentifiers.NameProperty)
                    {
                        names.Add(e.NewValue);
                    }
                };
                // Custom, not DataGrid: a DataGrid without the UIA Grid pattern is read as "zero columns and zero rows".
                Assert.Equal(AutomationControlType.Custom, peer.GetAutomationControlType());
                Assert.Equal("data grid", peer.GetLocalizedControlType());
                var value = Assert.IsAssignableFrom<IValueProvider>(peer);
                Assert.True(value.IsReadOnly);
                Assert.Equal("Results, 3 rows, 7 columns", value.Value);

                grid.Focus(NavigationMethod.Tab);
                window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
                window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
                window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
                Assert.Equal("Results, 3 rows, 7 columns; row 2, column status: pending", value.Value);
                Assert.Equal("Row 2 of 3, status: pending", peer.GetName());
                Assert.Contains("Row 2 of 3, status: pending", names);
                window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
                window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
                window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
                window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
                window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
                Assert.Equal("Results, 3 rows, 7 columns; row 2, column note: NULL", value.Value);
                Assert.DoesNotContain('—', value.Value!);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void The_editor_is_an_edit_control_whose_value_is_the_query()
    {
        // AvaloniaEdit has no automation peer: without this, screen readers heard nothing of a prefilled query.
        var (window, harness) = ShowPopulated();
        using (harness)
        {
            try
            {
                var area = Find<SqlEditorView>(window, "SqlEditor").TextEditor.TextArea;
                var peer = ControlAutomationPeer.CreatePeerForElement(area);
                Assert.Equal("SQL editor", peer.GetName());
                Assert.Equal(AutomationControlType.Edit, peer.GetAutomationControlType());
                var value = Assert.IsAssignableFrom<IValueProvider>(peer);
                Assert.False(value.IsReadOnly);
                Assert.Equal("SELECT * FROM sales.orders", value.Value);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void A_changed_automation_name_raises_the_name_changed_event()
    {
        // Windows raises a live-region event only from a Name change; Avalonia's generic peers do not raise one.
        var announcer = new LiveAnnouncer();
        var window = new Window { Content = announcer };
        window.Show();
        try
        {
            var peer = ControlAutomationPeer.CreatePeerForElement(announcer);
            var heard = new List<object?>();
            peer.PropertyChanged += (_, e) =>
            {
                if (e.Property == AutomationElementIdentifiers.NameProperty)
                {
                    heard.Add(e.NewValue);
                }
            };

            announcer.Text = "Running on orders-dev";
            announcer.Text = string.Empty;
            announcer.Text = "Running on orders-dev";

            Assert.Equal(["Running on orders-dev", string.Empty, "Running on orders-dev"], heard);
            Assert.Equal("Running on orders-dev", peer.GetName());

            // Any control: a tree row's or tab's name that changes in place.
            var button = new Button { Content = "x" };
            window.Content = button;
            var buttonPeer = ControlAutomationPeer.CreatePeerForElement(button);
            var names = new List<object?>();
            buttonPeer.PropertyChanged += (_, e) =>
            {
                if (e.Property == AutomationElementIdentifiers.NameProperty)
                {
                    names.Add(e.NewValue);
                }
            };
            AutomationProperties.SetName(button, "orders on orders-prod, PROD, selected, unsaved changes");
            Assert.Equal(["orders on orders-prod, PROD, selected, unsaved changes"], names);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Live_regions_speak_announcements_and_ticking_text_stays_silent()
    {
        var (window, harness) = ShowPopulated();
        using (harness)
        {
            try
            {
                var run = Find<LiveAnnouncer>(window, "RunAnnouncer");
                var auth = Find<LiveAnnouncer>(window, "AuthAnnouncer");
                foreach (var announcer in new[] { run, auth })
                {
                    Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(announcer));
                    Assert.False(announcer.Focusable);
                    Assert.Equal(default, announcer.Bounds.Size);
                    Assert.True(announcer.IsEffectivelyVisible);
                    Assert.Equal(AutomationControlType.Text, ControlAutomationPeer.CreatePeerForElement(announcer).GetAutomationControlType());
                }

                Assert.Equal("SELECT, 3 rows, 0 ms", Name(run));
                Assert.Equal(harness.Main.Execution.Announcement, run.Text);

                // The ticking telemetry, token countdown and banner lead keep their names but are not live.
                foreach (var ticking in new Control[]
                {
                    Find<StackPanel>(window, "Telemetry"),
                    Find<StackPanel>(window, "TokenSegment"),
                    Find<Border>(Find<AuthBannerView>(window, "AuthBanner"), "BannerFrame"),
                })
                {
                    Assert.Equal(AutomationLiveSetting.Off, AutomationProperties.GetLiveSetting(ticking));
                }

                Assert.Equal(harness.Main.Execution.TelemetryText, Name(Find<StackPanel>(window, "Telemetry")));
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Arrowing_through_the_palette_speaks_the_highlighted_row_and_its_place()
    {
        var (window, harness) = ShowPopulated();
        using (harness)
        {
            try
            {
                var announcer = Find<LiveAnnouncer>(window, "PaletteAnnouncer");
                window.KeyPressQwerty(PhysicalKey.K, CommandKey);
                PumpUntil(() => Find<TextBox>(window, "PaletteInput").IsFocused);
                window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
                PumpUntil(() => true);

                var row = Assert.IsType<PaletteCommandRow>(harness.Main.Palette.Highlighted);
                var count = harness.Main.Palette.Rows.Count(r => r.IsSelectable);
                Assert.Equal($"{row.AutomationName}, 2 of {count}", Name(announcer));
                Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(announcer));

                // The completion list and the profile switcher have their own, in their views.
                var editor = Find<SqlEditorView>(window, "SqlEditor");
                Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(Find<LiveAnnouncer>(editor, "CompletionAnnouncer")));
                var profiles = Find<ProfileListView>(window, "PopupProfiles");
                Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(Find<LiveAnnouncer>(profiles, "HighlightAnnouncer")));
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void S_sorts_the_grid_by_the_selected_cells_column_and_the_peer_says_so()
    {
        var (window, harness) = ShowPopulated();
        using (harness)
        {
            try
            {
                var grid = Find<ResultsGrid>(Find<ResultsPaneView>(window, "ResultsPane"), "Grid");
                var value = Assert.IsAssignableFrom<IValueProvider>(ControlAutomationPeer.CreatePeerForElement(grid));
                Assert.Contains("S sorts", ControlAutomationPeer.CreatePeerForElement(grid).GetHelpText(), StringComparison.Ordinal);
                grid.Focus(NavigationMethod.Tab);
                window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
                window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
                var set = grid.ResultSet!;
                var column = set.Columns[set.SelectedColumn].Name;

                window.KeyPressQwerty(PhysicalKey.S, RawInputModifiers.None);
                Assert.Equal(set.SelectedColumn, set.SortColumn);
                Assert.StartsWith($"Results, 3 rows, 7 columns, sorted by {column}, ascending; row ", value.Value, StringComparison.Ordinal);

                window.KeyPressQwerty(PhysicalKey.S, RawInputModifiers.None);
                Assert.StartsWith($"Results, 3 rows, 7 columns, sorted by {column}, descending; row ", value.Value, StringComparison.Ordinal);

                window.KeyPressQwerty(PhysicalKey.S, RawInputModifiers.None);
                Assert.Equal(-1, set.SortColumn);
                Assert.StartsWith("Results, 3 rows, 7 columns; row ", value.Value, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Editor_tabs_speak_their_connection_environment_and_selection()
    {
        var (window, harness) = ShowPopulated();
        using (harness)
        {
            try
            {
                var tab = harness.Main.Queries.Selected!;
                var button = window.GetVisualDescendants().OfType<Button>()
                    .Single(b => b.Classes.Contains("tab-title") && ReferenceEquals(b.DataContext, tab));
                Assert.Equal($"{tab.Title} on orders-dev, dev, selected, unsaved changes", Name(button));
            }
            finally
            {
                window.Close();
            }
        }
    }

    [Fact]
    public void Grid_summary_without_a_result_says_so()
    {
        Assert.Equal("No results", ResultsGridAutomationPeer.Describe(null));
    }

    [AvaloniaFact]
    public void Reduced_motion_stops_the_spinner_and_the_chevron_transition()
    {
        var (window, harness) = ExplorerViewTests.ShowTree();
        using (harness)
        {
            try
            {
                var spinner = new Stoat.App.Controls.Spinner();
                Find<Border>(window, "StatusBar").Child = new Panel { Children = { spinner } };
                PumpUntil(() => true);
                Assert.True(spinner.IsAnimated);
                var chevron = window.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("chevron"))
                    .GetVisualDescendants().OfType<Icon>().First();
                Assert.NotNull(chevron.Transitions);

                window.Classes.Add(ReducedMotion.ClassName);
                PumpUntil(() => true);
                Assert.False(spinner.IsAnimated);
                Assert.Null(chevron.Transitions);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData("0", false)]
    [InlineData("no", false)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Reduced_motion_override_parses(string? value, bool? expected)
    {
        Assert.Equal(expected, ReducedMotion.Parse(value));
    }

    [Fact]
    public void Reduced_motion_detect_honours_environment_override()
    {
        const string key = "STOAT_REDUCE_MOTION";
        var prior = Environment.GetEnvironmentVariable(key);
        try
        {
            Environment.SetEnvironmentVariable(key, "1");
            Assert.True(ReducedMotion.Detect());
            Environment.SetEnvironmentVariable(key, "0");
            Assert.False(ReducedMotion.Detect());
        }
        finally
        {
            Environment.SetEnvironmentVariable(key, prior);
        }
    }

    private static RawInputModifiers CommandKey =>
        Application.Current!.PlatformSettings?.HotkeyConfiguration.CommandModifiers == KeyModifiers.Meta
            ? RawInputModifiers.Meta
            : RawInputModifiers.Control;

    /// <summary>Two connections, orders-dev open with a tab on it, and a 3-row result in the grid.</summary>
    private static (MainWindow Window, TestHarness Harness) ShowPopulated()
    {
        var (window, harness) = ExplorerViewTests.ShowTree();
        ExplorerViewTests.OpenOrders(harness);
        harness.Executors.Respond = _ => FakeQueryExecutorFactory.Rows(ResultsViewTests.OrderColumns, ResultsViewTests.OrderRows(3));
        ResultsViewTests.OpenTab(window, harness, "SELECT * FROM sales.orders");
        harness.Main.Execution.RunCommand.Execute(null);
        PumpUntil(() => harness.Main.Execution.ShowData);
        PumpUntil(() => true);
        return (window, harness);
    }

    private static IEnumerable<ListBoxItem> TreeItems(Window window) =>
        window.GetVisualDescendants().OfType<ListBoxItem>().Where(i => i.IsEffectivelyVisible);

    /// <summary>The focus ring the adorner layer shows for <paramref name="control"/>, if any.</summary>
    private static Border? FocusRing(Visual control)
    {
        var layer = AdornerLayer.GetAdornerLayer(control);
        return layer?.Children.OfType<Control>()
            .Where(a => a.IsVisible && ReferenceEquals(AdornerLayer.GetAdornedElement(a), control))
            .SelectMany(a => a.GetSelfAndVisualDescendants().OfType<Border>())
            .FirstOrDefault(b => b.Classes.Contains("focus-ring"));
    }

    private static string? Name(Control control) => ControlAutomationPeer.CreatePeerForElement(control).GetName();

    /// <summary>Visible, enabled tab stops under <paramref name="root"/> whose automation peer has no name.</summary>
    private static IEnumerable<string> Unnamed(Visual root) =>
        Focusables(root)
            .Where(c => !IsSpoken(Name(c)))
            .Select(Describe);

    /// <summary>A real name: not empty, and not a type name a peer fell back to from non-text content.</summary>
    private static bool IsSpoken(string? name) =>
        !string.IsNullOrWhiteSpace(name)
        && !name.StartsWith("Avalonia.", StringComparison.Ordinal)
        && !name.StartsWith("Stoat.", StringComparison.Ordinal);

    private static IEnumerable<Control> Focusables(Visual root) =>
        root.GetVisualDescendants().OfType<Control>()
            .Where(c => c.Focusable && c.IsTabStop && c.IsEffectivelyVisible && c.IsEffectivelyEnabled);

    private static string Describe(Control c)
    {
        var path = string.Join(" > ", c.GetSelfAndVisualAncestors().OfType<Control>().Take(4)
            .Select(a => a.Name is { Length: > 0 } n ? $"{a.GetType().Name}#{n}" : a.GetType().Name));
        return path;
    }
}
