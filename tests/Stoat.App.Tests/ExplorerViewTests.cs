using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Stoat.App.Tests.Fakes;
using Stoat.App.Themes;
using Stoat.App.ViewModels;
using Stoat.App.Views;
using Stoat.Core.Connections;
using static Stoat.App.Tests.UiTestHelpers;

namespace Stoat.App.Tests;

/// <summary>Headless checks of the object tree in the real window.</summary>
public sealed class ExplorerViewTests
{
    [AvaloniaFact]
    public void The_keyboard_walks_the_tree_and_enter_opens_a_table_in_a_new_tab()
    {
        var (window, harness) = ShowTree();
        using (harness)
        {
            try
            {
                var vm = harness.Main.Explorer;
                var tree = Find<ExplorerView>(window, "ObjectTree");
                tree.FocusTree();
                PumpUntil(() => TreeList(window).IsKeyboardFocusWithin);

                // orders-dev, then Right opens it (and makes it the active connection).
                window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
                PumpUntil(() => vm.Rows.OfType<SchemaRow>().Any());
                Assert.True(harness.Main.Connections.Items[0].IsActive);

                // Down to sales (audit, public, sales), Right opens it, Right enters customers, Down to orders.
                Press(window, PhysicalKey.ArrowDown, 3);
                Assert.Equal("sales", ((SchemaRow)vm.Selected!).Name);
                window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
                PumpUntil(() => vm.Rows.OfType<TableRow>().Any());
                Press(window, PhysicalKey.ArrowRight, 1);
                Press(window, PhysicalKey.ArrowDown, 1);
                Assert.Equal("orders", ((TableRow)vm.Selected!).Name);

                // Focus follows the selection through rebuilds.
                Assert.True(TreeList(window).IsKeyboardFocusWithin);

                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                PumpUntil(() => harness.Main.Queries.HasTabs);
                Assert.Equal("orders", harness.Main.Queries.Selected!.Title);
                PumpUntil(() => Find<SqlEditorView>(window, "SqlEditor").TextEditor.Document.Text.StartsWith("SELECT *", StringComparison.Ordinal));

                // Left goes to the parent schema; Home and End jump to the ends.
                window.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.None);
                Assert.Equal("sales", ((SchemaRow)vm.Selected!).Name);
                window.KeyPressQwerty(PhysicalKey.End, RawInputModifiers.None);
                Assert.Equal("orders-prod", ((ConnectionRow)vm.Selected!).Name);
                window.KeyPressQwerty(PhysicalKey.Home, RawInputModifiers.None);
                Assert.Equal("orders-dev", ((ConnectionRow)vm.Selected!).Name);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Columns_show_token_coloured_badges_and_types()
    {
        var (window, harness) = ShowTree();
        using (harness)
        {
            try
            {
                OpenOrders(harness);
                PumpUntil(() => Badge(window, "PK") is not null && Badge(window, "FK") is not null);

                var theme = StoatThemes.Default;
                Assert.Equal(TokenColour(theme, "StatusWarningBrush"), BrushColour(Badge(window, "PK")!.BorderBrush));
                Assert.Equal(TokenColour(theme, "StatusInfoBrush"), BrushColour(Badge(window, "FK")!.BorderBrush));
                var type = window.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "uuid" && t.IsEffectivelyVisible);
                Assert.Equal(TokenColour(theme, "SyntaxTypeBrush"), BrushColour(type.Foreground));
                Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "~62,410" && t.IsEffectivelyVisible);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Permission_errors_show_inline_with_details_and_retry()
    {
        var (window, harness) = ShowTree();
        using (harness)
        {
            try
            {
                var vm = harness.Main.Explorer;
                vm.Expand(vm.Rows[0]);
                PumpUntil(() => vm.Rows.OfType<SchemaRow>().Any());
                vm.Expand(vm.Rows.OfType<SchemaRow>().First(s => s.Name == "audit"));
                PumpUntil(() => window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.StartsWith("42501", StringComparison.Ordinal) == true));

                var summary = window.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text?.StartsWith("42501", StringComparison.Ordinal) == true);
                Assert.Equal(TokenColour(StoatThemes.Default, "StatusErrorBrush"), BrushColour(summary.Foreground));
                var details = window.GetVisualDescendants().OfType<Button>().First(b => AutomationProperties.GetName(b) == "Error details");
                details.Command!.Execute(details.CommandParameter);
                PumpUntil(() => window.GetVisualDescendants().OfType<SelectableTextBlock>()
                    .Any(t => t.Text == "GRANT USAGE ON SCHEMA audit TO stoat_reader;" && t.IsEffectivelyVisible));
                Assert.Contains(window.GetVisualDescendants().OfType<Button>(), b => AutomationProperties.GetName(b) == "Retry" && b.IsEffectivelyVisible);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Typing_in_the_filter_box_flattens_the_tree()
    {
        var (window, harness) = ShowTree();
        using (harness)
        {
            try
            {
                var vm = harness.Main.Explorer;
                vm.Expand(vm.Rows[0]);
                PumpUntil(() => vm.Rows.OfType<SchemaRow>().Any());

                var filter = Find<TextBox>(window, "FilterBox");
                Assert.True(filter.IsEnabled);
                filter.Focus();
                window.KeyTextInput("cust");
                PumpUntil(() => vm.Rows.OfType<ColumnRow>().Any() && !vm.Rows.OfType<ExplorerMessageRow>().Any());

                Assert.Equal(["customers", "orders"], vm.Rows.OfType<TableRow>().Select(t => t.Name));
                Assert.Equal("customer_id", vm.Rows.OfType<ColumnRow>().Single().Name);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Tree_controls_have_automation_names()
    {
        var (window, harness) = ShowTree();
        using (harness)
        {
            try
            {
                OpenOrders(harness);
                harness.Main.Explorer.Expand(harness.Main.Explorer.Rows.OfType<IndexFolderRow>().Single());
                PumpUntil(() => harness.Main.Explorer.Rows.OfType<IndexRow>().Any());
                PumpUntil(() => true);

                var unnamed = window.GetVisualDescendants()
                    .OfType<Control>()
                    .Where(c => c is Button or TextBox)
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

    internal static (MainWindow Window, TestHarness Harness) ShowTree(StoatTheme? theme = null) =>
        ShowHarness(theme ?? StoatThemes.Default, h =>
        {
            h.Store.Saved.Add(Sample.Connection("orders-dev", EnvironmentKind.Dev, profile: "acme-dev", cluster: "devcluster"));
            h.Store.Saved.Add(Sample.Connection("orders-prod", EnvironmentKind.Prod));
        });

    /// <summary>Opens orders-dev, sales, orders and selects orders.</summary>
    internal static void OpenOrders(TestHarness harness)
    {
        var vm = harness.Main.Explorer;
        vm.Expand(vm.Rows[0]);
        PumpUntil(() => vm.Rows.OfType<SchemaRow>().Any());
        vm.Expand(vm.Rows.OfType<SchemaRow>().Single(s => s.Name == "sales"));
        PumpUntil(() => vm.Rows.OfType<TableRow>().Any());
        vm.Expand(vm.Rows.OfType<TableRow>().Single(t => t.Name == "orders"));
        PumpUntil(() => vm.Rows.OfType<ColumnRow>().Any());
    }

    private static ListBox TreeList(Window window) =>
        window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "TreeList");

    private static Border? Badge(Window window, string text) =>
        window.GetVisualDescendants().OfType<Border>()
            .FirstOrDefault(b => b.Classes.Contains("badge") && b.IsEffectivelyVisible && b.Child is TextBlock { Text: var t } && t == text);

    private static void Press(Window window, PhysicalKey key, int times)
    {
        for (var i = 0; i < times; i++)
        {
            window.KeyPressQwerty(key, RawInputModifiers.None);
            PumpUntil(() => true);
        }
    }
}
