using Stoat.App.Tests.Fakes;
using Stoat.App.ViewModels;
using Stoat.Core.Connections;
using Stoat.Core.Schema;

namespace Stoat.App.Tests.ViewModels;

public sealed class CommandPaletteViewModelTests
{
    private readonly List<string> _ran = [];
    private readonly List<PaletteObject> _opened = [];

    [Fact]
    public void Browsing_lists_groups_in_fixed_order_and_skips_commands_that_do_not_apply()
    {
        var palette = Palette();
        palette.Open();

        Assert.Equal(["Query", "Connection", "View"], palette.Rows.OfType<PaletteHeaderRow>().Select(h => h.Text));
        Assert.DoesNotContain(palette.Rows.OfType<PaletteCommandRow>(), r => r.Title == "Edit connection");
        Assert.IsType<PaletteHeaderRow>(palette.Rows[0]);
        Assert.Equal("New tab", ((PaletteCommandRow)palette.Highlighted!).Title);
        Assert.True(palette.Highlighted!.IsHighlighted);
    }

    [Fact]
    public void Searching_ranks_fuzzy_matches_across_groups_without_headings()
    {
        var palette = Palette();
        palette.Open();

        palette.Query = "fmt";

        var rows = palette.Rows.Cast<PaletteCommandRow>().ToList();
        Assert.Equal("Format SQL", rows[0].Title);
        Assert.Equal([0, 3, 5], rows[0].Matched);
        Assert.Equal([new TitleSegment("F", true), new TitleSegment("or", false), new TitleSegment("m", true), new TitleSegment("a", false), new TitleSegment("t", true), new TitleSegment(" SQL", false)], rows[0].Segments);
    }

    [Fact]
    public void Nothing_matching_says_so()
    {
        var palette = Palette();
        palette.Open("qqqq");

        Assert.True(palette.IsEmpty);
        Assert.Equal("No commands match \"qqqq\"", palette.EmptyText);
        Assert.Null(palette.Highlighted);
    }

    [Fact]
    public void Greater_than_restricts_to_commands_and_at_searches_objects()
    {
        var palette = Palette();
        palette.Open(">theme");
        Assert.Equal("Change theme", Assert.Single(palette.Rows.Cast<PaletteCommandRow>()).Title);
        Assert.False(palette.IsObjectMode);

        palette.Query = "@ord";
        Assert.True(palette.IsObjectMode);
        var objects = palette.Rows.Cast<PaletteObjectRow>().ToList();
        Assert.Equal("orders", objects[0].Title);
        Assert.False(objects[0].IsColumn);
        Assert.Equal("~62,410", objects[0].Detail);
        Assert.Contains(objects, o => o.Title == "orders.customer_id" && o.Detail == "uuid");
    }

    [Fact]
    public void Arrows_skip_headings_and_stop_at_the_ends()
    {
        var palette = Palette();
        palette.Open();

        palette.Move(-1);
        Assert.Equal("New tab", ((PaletteCommandRow)palette.Highlighted!).Title);
        palette.Move(3);
        Assert.Equal("New connection", ((PaletteCommandRow)palette.Highlighted!).Title);
        palette.Move(100);
        Assert.Equal("Collapse explorer", ((PaletteCommandRow)palette.Highlighted!).Title);
    }

    [Fact]
    public void Arrows_announce_the_highlighted_row_and_its_place_once()
    {
        var palette = Palette();
        palette.Open();
        var heard = new List<string>();
        palette.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CommandPaletteViewModel.HighlightAnnouncement) && palette.HighlightAnnouncement.Length > 0)
            {
                heard.Add(palette.HighlightAnnouncement);
            }
        };
        var count = palette.Rows.Count(r => r.IsSelectable);
        Assert.Equal(string.Empty, palette.HighlightAnnouncement);

        palette.Move(1);
        var row = (PaletteCommandRow)palette.Highlighted!;
        Assert.Equal($"{row.AutomationName}, 2 of {count}", palette.HighlightAnnouncement);

        // At the end the highlight stays put: the same row is not announced again.
        palette.Move(100);
        palette.Move(1);
        Assert.Equal(2, heard.Count);
        Assert.EndsWith($", {count} of {count}", heard[^1], StringComparison.Ordinal);

        palette.Query = "@orders";
        Assert.Equal(string.Empty, palette.HighlightAnnouncement);
        palette.Move(0);
        Assert.StartsWith("Table sales.orders, ~62,410, 1 of ", palette.HighlightAnnouncement, StringComparison.Ordinal);

        palette.Close();
        Assert.Equal(string.Empty, palette.HighlightAnnouncement);
    }

    [Fact]
    public void Enter_runs_the_command_and_closes()
    {
        var palette = Palette();
        palette.Open("format");

        palette.Activate();

        Assert.Equal(["Format SQL"], _ran);
        Assert.False(palette.IsOpen);
        Assert.Empty(palette.Rows);
        Assert.Equal(string.Empty, palette.Query);
    }

    [Fact]
    public void Choosing_an_object_hands_it_to_the_host()
    {
        var palette = Palette();
        palette.Open("@customers");

        palette.Activate();

        Assert.Equal("customers", Assert.Single(_opened).Table.Name);
        Assert.False(palette.IsOpen);
    }

    [Fact]
    public void Escape_clears_the_query_then_closes()
    {
        var palette = Palette();
        palette.Open("fmt");

        palette.Escape();
        Assert.True(palette.IsOpen);
        Assert.Equal(string.Empty, palette.Query);
        Assert.Contains(palette.Rows, r => r is PaletteHeaderRow);

        palette.Escape();
        Assert.False(palette.IsOpen);
    }

    [Theory]
    [InlineData("Format SQL", "fs", true)]
    [InlineData("Format SQL", "FORMAT", true)]
    [InlineData("Format SQL", "sf", false)]
    [InlineData("Format SQL", "format sql", true)]
    [InlineData("Close tab", "xyz", false)]
    public void Fuzzy_matches_characters_in_order(string text, string query, bool matches) =>
        Assert.Equal(matches, CommandPaletteViewModel.Fuzzy(text, query) is not null);

    [Fact]
    public void Fuzzy_prefers_prefixes_and_word_starts()
    {
        var prefix = CommandPaletteViewModel.Fuzzy("Show plan", "sh")!.Value.Score;
        var inner = CommandPaletteViewModel.Fuzzy("Refresh schema", "sh")!.Value.Score;
        Assert.True(prefix > inner);
    }

    [Fact]
    public async Task The_shell_palette_lists_the_active_catalogue_and_opens_a_table_in_a_tab()
    {
        var ui = new QueueDispatcher();
        using var h = new TestHarness(ui);
        h.Store.Saved.Add(Sample.Connection("orders-dev", EnvironmentKind.Dev, profile: "acme-dev", cluster: "devcluster"));
        await h.Main.InitializeAsync(TestContext.Current.CancellationToken);
        ui.Drain();
        h.Main.Connections.Activate(h.Main.Connections.Items[0]);
        ui.Drain();

        h.Main.OpenCommandPaletteCommand.Execute(null);
        h.Main.Palette.Query = "@orders";
        await ui.UntilAsync(() => h.Main.Palette.Rows.OfType<PaletteObjectRow>().Any(o => o.Title == "orders"));

        h.Main.Palette.Activate();

        Assert.Equal("orders", h.Main.Queries.Selected!.Title);
        Assert.False(h.Main.Palette.IsOpen);
    }

    [Fact]
    public async Task The_shell_palette_runs_format_on_the_selected_tab()
    {
        var ui = new QueueDispatcher();
        using var h = new TestHarness(ui);
        await h.Main.InitializeAsync(TestContext.Current.CancellationToken);
        ui.Drain();
        var tab = h.Main.Queries.NewTab(null);
        tab.Sql = "select 1";

        h.Main.OpenCommandPaletteCommand.Execute(null);
        h.Main.Palette.Query = "format";
        h.Main.Palette.Activate();

        Assert.Equal("SELECT 1\n", tab.Sql);
    }

    private CommandPaletteViewModel Palette()
    {
        var palette = new CommandPaletteViewModel();
        PaletteCommand Command(CommandGroup group, string title, Func<bool>? canRun = null) =>
            new(group, title, string.Empty, "IconPlus", () => _ran.Add(title), canRun);
        palette.Configure(
            [
                Command(CommandGroup.Query, "New tab"),
                Command(CommandGroup.Query, "Close tab"),
                Command(CommandGroup.Query, "Format SQL"),
                Command(CommandGroup.Connection, "New connection"),
                Command(CommandGroup.Connection, "Edit connection", () => false),
                Command(CommandGroup.Connection, "Refresh schema"),
                Command(CommandGroup.View, "Change theme"),
                Command(CommandGroup.View, "Show plan"),
                Command(CommandGroup.View, "Collapse explorer"),
            ],
            Objects,
            _opened.Add);
        return palette;
    }

    private static IEnumerable<PaletteObject> Objects()
    {
        var orders = new TableSummary("sales", "orders", TableKind.Table, 62410);
        var customers = new TableSummary("sales", "customers", TableKind.Table, 18204);
        yield return new PaletteObject(customers, null);
        yield return new PaletteObject(orders, null);
        yield return new PaletteObject(orders, new ColumnInfo("customer_id", 2, "uuid", false, false, false, null));
    }
}
