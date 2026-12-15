using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Stoat.App.Editor;
using Stoat.App.Tests.Fakes;
using Stoat.App.Themes;
using Stoat.App.ViewModels;
using Stoat.App.Views;
using static Stoat.App.Tests.UiTestHelpers;

namespace Stoat.App.Tests;

/// <summary>Headless checks of the editor, its tabs, completion and the command palette in the real window.</summary>
public sealed class EditorViewTests
{
    private static KeyModifiers CommandKey =>
        Application.Current!.PlatformSettings?.HotkeyConfiguration.CommandModifiers ?? KeyModifiers.Control;

    [AvaloniaFact]
    public void Typing_after_from_offers_tables_and_enter_inserts_one()
    {
        var (window, harness) = ExplorerViewTests.ShowTree();
        using (harness)
        {
            try
            {
                var editor = OpenBlankTab(window, harness);
                window.KeyTextInput("SELECT * FROM sales.");
                var completion = harness.Main.Queries.Completion;
                PumpUntil(() => completion.IsOpen && completion.Items.Any(r => r.Item.Label == "orders"));
                Assert.True(Find<Border>(Find<SqlEditorView>(window, "SqlEditor"), "CompletionPopup").IsEffectivelyVisible);

                window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
                Assert.Equal("orders", completion.Selected!.Item.Label);
                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);

                Assert.Equal("SELECT * FROM sales.orders", editor.Document.Text);
                Assert.False(completion.IsOpen);
                Assert.Equal(editor.Document.TextLength, editor.CaretOffset);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Ctrl_space_opens_completion_and_escape_closes_it_without_editing()
    {
        var (window, harness) = ExplorerViewTests.ShowTree();
        using (harness)
        {
            try
            {
                var editor = OpenBlankTab(window, harness);
                window.KeyTextInput("SELECT ");
                var completion = harness.Main.Queries.Completion;
                Assert.False(completion.IsOpen);

                window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.Control);
                PumpUntil(() => completion.IsOpen);
                window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);

                Assert.False(completion.IsOpen);
                Assert.Equal("SELECT ", editor.Document.Text);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Tab_indents_two_spaces_and_the_status_bar_follows_the_caret()
    {
        var (window, harness) = ExplorerViewTests.ShowTree();
        using (harness)
        {
            try
            {
                var editor = OpenBlankTab(window, harness);
                window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
                window.KeyTextInput("1");
                PumpUntil(() => true);

                Assert.Equal("  1", editor.Document.Text);
                Assert.Equal("Ln 1, Col 4", Find<TextBlock>(window, "CursorStatus").Text);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Each_tab_keeps_its_own_text_and_undo_history()
    {
        var (window, harness) = ExplorerViewTests.ShowTree();
        using (harness)
        {
            try
            {
                var editor = OpenBlankTab(window, harness);
                window.KeyTextInput("one");
                var first = harness.Main.Queries.Selected!;
                OpenBlankTab(window, harness);
                window.KeyTextInput("two");

                harness.Main.Queries.Select(first);
                PumpUntil(() => editor.Document.Text == "one");
                harness.Main.Queries.SelectNext(1);
                PumpUntil(() => editor.Document.Text == "two");
                editor.Undo();
                Assert.Equal(string.Empty, editor.Document.Text);
                Assert.Equal("one", first.Sql);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Keywords_strings_and_known_tables_take_their_syntax_colours()
    {
        var (window, harness) = ExplorerViewTests.ShowTree();
        using (harness)
        {
            try
            {
                ExplorerViewTests.OpenOrders(harness);
                var tab = harness.Main.Queries.NewTab(harness.Main.Connections.Active!.Connection);
                tab.Sql = "SELECT 'x' FROM orders";
                PumpUntil(() => true);
                var colorizer = Find<SqlEditorView>(window, "SqlEditor").TextEditor.TextArea.TextView.LineTransformers.OfType<SqlColorizer>().Single();

                Assert.Equal(TokenColour(StoatThemes.Default, "SyntaxKeywordBrush"), BrushColour(colorizer.Syntax.Keyword));
                Assert.Equal(TokenColour(StoatThemes.Default, "SyntaxStringBrush"), BrushColour(colorizer.Syntax.StringLiteral));
                Assert.Contains("orders", colorizer.KnownRelations);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Command_keys_open_close_and_cycle_tabs()
    {
        var (window, harness) = ExplorerViewTests.ShowTree();
        using (harness)
        {
            try
            {
                var tabs = harness.Main.Queries;
                window.KeyPressQwerty(PhysicalKey.T, ToRaw(CommandKey));
                window.KeyPressQwerty(PhysicalKey.T, ToRaw(CommandKey));
                PumpUntil(() => tabs.Tabs.Count == 2);
                Assert.Equal("Query 2", tabs.Selected!.Title);

                window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.Control);
                Assert.Equal("Query 1", tabs.Selected!.Title);

                window.KeyPressQwerty(PhysicalKey.W, ToRaw(CommandKey));
                PumpUntil(() => tabs.Tabs.Count == 1);
                Assert.Equal("Query 2", tabs.Selected!.Title);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Closing_a_dirty_tab_shows_the_inline_question()
    {
        var (window, harness) = ExplorerViewTests.ShowTree();
        using (harness)
        {
            try
            {
                OpenBlankTab(window, harness);
                window.KeyTextInput("select 1");
                window.KeyPressQwerty(PhysicalKey.W, ToRaw(CommandKey));
                PumpUntil(() => Find<Border>(window, "CloseBar").IsEffectivelyVisible);
                Assert.Equal("Close Query 1 with unsaved changes?", Find<TextBlock>(window, "ClosePrompt").Text);

                Find<Button>(window, "CloseDiscard").Command!.Execute(null);
                PumpUntil(() => !harness.Main.Queries.HasTabs);
                Assert.True(Find<TextBlock>(window, "EditorEmpty").IsEffectivelyVisible);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void The_close_bar_takes_focus_on_Save_and_Esc_cancels_it()
    {
        var (window, harness) = ExplorerViewTests.ShowTree();
        using (harness)
        {
            try
            {
                OpenBlankTab(window, harness);
                window.KeyTextInput("select 1");
                window.KeyPressQwerty(PhysicalKey.W, ToRaw(CommandKey));
                PumpUntil(() => Find<Button>(window, "CloseSave").IsFocused);
                var keys = AccessibilityTests.AccessKeys(window).ToList();
                Assert.Contains(('S', "Save"), keys);
                Assert.Contains(('D', "Discard"), keys);
                Assert.Contains(('C', "Cancel"), keys);
                Assert.Equal(keys.Count, keys.Select(k => k.Key).Distinct().Count());

                window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                PumpUntil(() => !harness.Main.Queries.IsConfirmingClose);
                Assert.True(harness.Main.Queries.HasTabs);
                Assert.False(Find<Border>(window, "CloseBar").IsEffectivelyVisible);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void The_palette_opens_on_command_k_and_enter_runs_the_highlighted_command()
    {
        var (window, harness) = ExplorerViewTests.ShowTree();
        using (harness)
        {
            try
            {
                window.KeyPressQwerty(PhysicalKey.K, ToRaw(CommandKey));
                var palette = harness.Main.Palette;
                PumpUntil(() => palette.IsOpen && Find<TextBox>(window, "PaletteInput").IsFocused);

                window.KeyTextInput("new tab");
                PumpUntil(() => palette.Highlighted is PaletteCommandRow { Title: "New tab" });
                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);

                PumpUntil(() => harness.Main.Queries.HasTabs);
                Assert.False(palette.IsOpen);
                Assert.False(Find<Border>(window, "PaletteScrim").IsVisible);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Escape_clears_the_palette_query_then_closes_it()
    {
        var (window, harness) = ExplorerViewTests.ShowTree();
        using (harness)
        {
            try
            {
                harness.Main.OpenCommandPaletteCommand.Execute(null);
                var palette = harness.Main.Palette;
                PumpUntil(() => Find<TextBox>(window, "PaletteInput").IsFocused);
                window.KeyTextInput("theme");
                PumpUntil(() => palette.Query == "theme");

                window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                Assert.True(palette.IsOpen);
                Assert.Equal(string.Empty, palette.Query);
                window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                Assert.False(palette.IsOpen);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void The_dirty_dot_shows_until_saved()
    {
        var (window, harness) = ExplorerViewTests.ShowTree();
        using (harness)
        {
            try
            {
                OpenBlankTab(window, harness);
                window.KeyTextInput("select 1");
                PumpUntil(() => DirtyDot(window)?.IsEffectivelyVisible == true);

                window.KeyPressQwerty(PhysicalKey.S, ToRaw(CommandKey));
                PumpUntil(() => !harness.Main.Queries.Selected!.IsDirty);
                Assert.False(DirtyDot(window)?.IsEffectivelyVisible ?? false);
                Assert.Equal("select 1", Assert.Single(harness.Saver.Saved).Text);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void Multiline_comment_toggle_rehighlights_following_lines()
    {
        var (window, harness) = ExplorerViewTests.ShowTree();
        using (harness)
        {
            try
            {
                var editor = OpenBlankTab(window, harness);
                editor.Text = "select 1\nselect 2";
                PumpUntil(() => editor.TextArea.TextView.GetVisualLine(2) is not null);
                var commentColour = TokenColour(StoatThemes.Default, "SyntaxCommentBrush");

                Color? FirstTokenColourOnLine2()
                {
                    editor.TextArea.TextView.EnsureVisualLines();
                    var line2 = editor.TextArea.TextView.GetVisualLine(2);
                    var brush = line2?.Elements.FirstOrDefault()?.TextRunProperties.ForegroundBrush;
                    return brush is ISolidColorBrush solid ? solid.Color : null;
                }

                Assert.NotEqual(commentColour, FirstTokenColourOnLine2());

                // Open /* on line 1 without touching line 2; line 2 should repaint as comment.
                editor.Document.Insert(0, "/* ");
                PumpUntil(() => FirstTokenColourOnLine2() == commentColour);

                // Closing */ on line 1 should return line 2 to keyword colouring.
                editor.Document.Insert(editor.Document.GetLineByNumber(1).EndOffset, " */");
                PumpUntil(() => FirstTokenColourOnLine2() != commentColour);
            }
            finally
            {
                window.Close();
            }
        }
    }

    private static Ellipse? DirtyDot(Window window) =>
        window.GetVisualDescendants().OfType<Ellipse>().FirstOrDefault(e => e.Classes.Contains("dirty"));

    /// <summary>Opens a blank tab on the active connection with the editor focused.</summary>
    private static AvaloniaEdit.TextEditor OpenBlankTab(Window window, TestHarness harness)
    {
        var tree = harness.Main.Explorer;
        if (!tree.Rows.OfType<SchemaRow>().Any())
        {
            tree.Expand(tree.Rows[0]);
            PumpUntil(() => tree.Rows.OfType<SchemaRow>().Any());
        }

        harness.Main.NewTab();
        var editor = Find<SqlEditorView>(window, "SqlEditor").TextEditor;
        PumpUntil(() => editor.TextArea.IsFocused);
        return editor;
    }

    private static RawInputModifiers ToRaw(KeyModifiers modifiers) =>
        (modifiers.HasFlag(KeyModifiers.Control) ? RawInputModifiers.Control : 0)
        | (modifiers.HasFlag(KeyModifiers.Meta) ? RawInputModifiers.Meta : 0);
}
