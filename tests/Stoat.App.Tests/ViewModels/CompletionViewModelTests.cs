using Stoat.App.Tests.Fakes;
using Stoat.App.ViewModels;
using Stoat.Core.Connections;
using Stoat.Core.Sql;

namespace Stoat.App.Tests.ViewModels;

public sealed class CompletionViewModelTests : IDisposable
{
    private readonly QueueDispatcher _ui = new();
    private readonly TestHarness _h;

    public CompletionViewModelTests()
    {
        _h = new TestHarness(_ui);
    }

    private CompletionViewModel Completion => _h.Main.Queries.Completion;

    private ConnectionProfile Active => _h.Main.Connections.Active!.Connection;

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task Tables_after_from_load_in_the_background_then_replace_the_keywords()
    {
        await StartAsync();
        _h.Introspectors.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string text = "SELECT * FROM sales.";

        Completion.Request(Active, text, text.Length, explicitRequest: false);

        Assert.True(Completion.IsOpen);
        Assert.True(Completion.IsIntrospecting);
        Assert.All(Completion.Items, r => Assert.True(r.IsKeyword));

        _h.Introspectors.Gate.SetResult();
        await Completion.LoadTask;
        await _ui.UntilAsync(() => !Completion.IsIntrospecting);

        Assert.Equal(["customers", "orders"], Completion.Items.Select(r => r.Item.Label));
        Assert.All(Completion.Items, r => Assert.True(r.IsTable));
        Assert.Same(Completion.Items[0], Completion.Selected);
        Assert.True(Completion.Items[0].IsSelected);
    }

    [Fact]
    public async Task Typing_a_word_opens_but_a_space_alone_does_not()
    {
        await StartAsync();

        Completion.Request(Active, "SELECT ", 7, explicitRequest: false);
        Assert.False(Completion.IsOpen);

        Completion.Request(Active, "SELECT co", 9, explicitRequest: false);
        Assert.True(Completion.IsOpen);
        Assert.Contains(Completion.Items, r => r.Item.Label == "count");
        var count = Completion.Items.First(r => r.Item.Label == "count");
        Assert.Equal("co", count.LabelMatch);
        Assert.Equal("unt", count.LabelAfter);

        // The word ends: a popover opened by typing closes.
        Completion.Update("SELECT co ", 10);
        Assert.False(Completion.IsOpen);
    }

    [Fact]
    public async Task Ctrl_space_opens_with_nothing_typed_and_stays_open()
    {
        await StartAsync();

        Completion.Request(Active, "SELECT ", 7, explicitRequest: true);
        Assert.True(Completion.IsOpen);
        Assert.True(Completion.HasItems);

        Completion.Update("SELECT  ", 8);
        Assert.True(Completion.IsOpen);
    }

    [Fact]
    public async Task Accepting_replaces_the_typed_prefix_and_closes()
    {
        await StartAsync();
        const string text = "SELECT * FROM sales.or";
        await LoadAsync(text);

        var edit = Completion.Accept();

        Assert.Equal(new CompletionEdit(20, 2, "orders"), edit);
        Assert.False(Completion.IsOpen);
        Assert.Empty(Completion.Items);
        Assert.Null(Completion.Accept());
    }

    [Fact]
    public async Task Moving_clamps_at_both_ends_and_the_doc_follows()
    {
        await StartAsync();
        await LoadAsync("SELECT * FROM sales.");

        Completion.Move(-1);
        Assert.Equal("customers", Completion.Selected!.Item.Label);
        Completion.Move(5);
        Assert.Equal("orders", Completion.Selected!.Item.Label);
        Assert.False(Completion.Items[0].IsSelected);
        Assert.Equal(Completion.Selected.Item.Doc, Completion.Doc);
        Assert.Equal(Completion.Doc.Length > 0, Completion.HasDoc);
    }

    [Fact]
    public async Task Moving_announces_the_suggestion_and_its_place_and_typing_clears_it()
    {
        await StartAsync();
        await LoadAsync("SELECT * FROM sales.");
        Assert.Equal(string.Empty, Completion.HighlightAnnouncement);

        Completion.Move(1);
        var row = Completion.Selected!;
        Assert.Equal($"{row.AutomationName}, 2 of {Completion.Items.Count}", Completion.HighlightAnnouncement);
        Assert.StartsWith("Table orders", Completion.HighlightAnnouncement, StringComparison.Ordinal);

        Completion.Close();
        Assert.Equal(string.Empty, Completion.HighlightAnnouncement);
    }

    [Fact]
    public async Task No_matches_names_what_was_searched()
    {
        await StartAsync();
        await LoadAsync("SELECT * FROM sales.zzz");

        Assert.True(Completion.IsOpen);
        Assert.True(Completion.IsEmpty);
        Assert.False(Completion.HasItems);
        Assert.Contains("\"zzz\"", Completion.EmptyText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_connection_only_keywords_and_functions_are_offered()
    {
        await StartAsync();

        Completion.Request(null, "SEL", 3, explicitRequest: false);

        Assert.True(Completion.IsOpen);
        Assert.False(Completion.IsIntrospecting);
        Assert.Equal("SELECT", Completion.Items[0].Item.Label);
        Assert.Equal(CompletionKind.Keyword, Completion.Items[0].Item.Kind);
    }

    [Fact]
    public async Task Relation_names_come_from_the_cache_only()
    {
        await StartAsync();
        Assert.DoesNotContain("orders", Completion.RelationNames(Active));

        await LoadAsync("SELECT * FROM sales.");

        var names = Completion.RelationNames(Active);
        Assert.Contains("sales", names);
        Assert.Contains("orders", names);
        Assert.Empty(Completion.RelationNames(null));
    }

    [Fact]
    public async Task Catalogue_changes_reach_the_editor_on_the_ui_thread()
    {
        await StartAsync();
        var raised = 0;
        Completion.CatalogueChanged += (_, _) => raised++;

        await LoadAsync("SELECT * FROM sales.");

        Assert.True(raised > 0);
    }

    [Fact]
    public async Task Changing_tabs_closes_the_popover()
    {
        await StartAsync();
        _h.Main.Queries.NewTab(Active);
        Completion.Request(Active, "SEL", 3, explicitRequest: false);
        Assert.True(Completion.IsOpen);

        _h.Main.Queries.NewTab(Active);

        Assert.False(Completion.IsOpen);
    }

    private async Task StartAsync()
    {
        _h.Store.Saved.Add(Sample.Connection("orders-dev", EnvironmentKind.Dev, profile: "acme-dev", cluster: "devcluster"));
        await _h.Main.InitializeAsync(TestContext.Current.CancellationToken);
        _ui.Drain();
        _h.Main.Connections.Activate(_h.Main.Connections.Items[0]);
        _ui.Drain();
    }

    /// <summary>Requests at the end of <paramref name="text"/> and waits for the catalogue to arrive.</summary>
    private async Task LoadAsync(string text)
    {
        Completion.Request(Active, text, text.Length, explicitRequest: true);
        for (var i = 0; i < 5 && Completion.IsIntrospecting; i++)
        {
            await Completion.LoadTask;
            _ui.Drain();
        }

        await _ui.UntilAsync(() => !Completion.IsIntrospecting);
    }
}
