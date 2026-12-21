using Stoat.App.Tests.Fakes;
using Stoat.App.ViewModels;
using Stoat.Core.Auth;
using Stoat.Core.Connections;
using Stoat.Core.Schema;

namespace Stoat.App.Tests.ViewModels;

public sealed class ExplorerViewModelTests : IDisposable
{
    private readonly QueueDispatcher _ui = new();
    private readonly TestHarness _h;

    public ExplorerViewModelTests()
    {
        _h = new TestHarness(_ui);
    }

    private ExplorerViewModel Explorer => _h.Main.Explorer;

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task Saved_connections_are_the_closed_roots_of_the_tree()
    {
        await StartAsync(activate: false);

        var rows = Explorer.Rows.ToList();
        Assert.Equal(["orders-dev", "orders-prod"], rows.Cast<ConnectionRow>().Select(r => r.Name));
        Assert.All(rows, r => Assert.False(r.IsExpanded));
        Assert.Equal(0, _h.Introspectors.Created);
    }

    [Fact]
    public async Task Opening_a_connection_activates_it_and_lists_its_schemas()
    {
        await StartAsync(activate: false);
        _h.Introspectors.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Explorer.Expand(Explorer.Rows[0]);

        Assert.True(_h.Main.Connections.Items[0].IsActive);
        Assert.Equal(1, _h.Introspectors.Created);
        Assert.Equal(["orders-dev", "Introspecting…", "orders-prod"], Texts());

        _h.Introspectors.Gate.SetResult();
        await _ui.UntilAsync(() => Explorer.Rows.OfType<SchemaRow>().Any());
        Assert.Equal(["orders-dev", "audit", "public", "sales", "orders-prod"], Texts());
        var audit = Explorer.Rows.OfType<SchemaRow>().First();
        Assert.True(audit.IsLocked);
        Assert.Equal("2", Explorer.Rows.OfType<SchemaRow>().Last().CountText);
    }

    [Fact]
    public async Task Opening_another_connection_closes_the_first_and_keeps_its_cache()
    {
        await StartAsync();
        await OpenAsync("sales");

        Explorer.Expand(Explorer.Rows.OfType<ConnectionRow>().Last());
        await _ui.UntilAsync(() => Explorer.Rows.OfType<SchemaRow>().Any());

        var first = Explorer.Rows.OfType<ConnectionRow>().First();
        Assert.False(first.IsExpanded);
        Assert.True(_h.Main.Connections.Items[1].IsActive);

        // Back to the first: its schemas come straight from the cache, without a round trip.
        Explorer.Expand(first);
        Assert.Contains("sales", Texts());
        Assert.Equal(2, _h.Introspectors.Calls("schemas"));
    }

    [Fact]
    public async Task Tables_show_row_estimates_and_columns_show_type_keys_and_nullability()
    {
        await StartAsync();
        await OpenAsync("sales");
        await OpenAsync("orders");

        var orders = Explorer.Rows.OfType<TableRow>().Single(t => t.Name == "orders");
        Assert.Equal("~62,410", orders.EstimateText);

        var columns = Explorer.Rows.OfType<ColumnRow>().ToList();
        Assert.Equal(["id", "customer_id", "note"], columns.Select(c => c.Name));
        Assert.True(columns[0].IsPrimaryKey);
        Assert.Equal("uuid", columns[0].DataType);
        Assert.True(columns[1].IsForeignKey);
        Assert.Equal("→ sales.customers.id", columns[1].ForeignKeyToolTip);
        Assert.True(columns[2].IsNullable);
        Assert.Equal("Column note, text, nullable", columns[2].AutomationName);

        var folder = Explorer.Rows.OfType<IndexFolderRow>().Single();
        Assert.Equal(2, folder.Count);
        Explorer.Expand(folder);
        Assert.Equal(["orders_pkey", "orders_customer_idx"], Explorer.Rows.OfType<IndexRow>().Select(i => i.Name));
        Assert.True(Explorer.Rows.OfType<IndexRow>().First().IsPrimary);
    }

    [Fact]
    public async Task Types_and_primary_key_definitions_are_shortened_with_the_full_text_kept()
    {
        await StartAsync();
        _h.Introspectors.Details["sales"]["orders"] = new TableDetail(
            [new("id", 1, "character varying(36)", false, true, false, null), new("placed_at", 2, "timestamp with time zone", false, false, false, null)],
            [new("orders_pkey", ["id"], true, true, "btree_index (id) INCLUDE (placed_at)"), new("orders_placed_idx", ["placed_at"], false, false, "btree_index (placed_at) INCLUDE (id)")]);
        await OpenAsync("sales");
        await OpenAsync("orders");
        Explorer.Expand(Explorer.Rows.OfType<IndexFolderRow>().Single());

        var columns = Explorer.Rows.OfType<ColumnRow>().ToList();
        Assert.Equal(["varchar(36)", "timestamptz"], columns.Select(c => c.DataType));
        Assert.Equal("character varying(36)", columns[0].FullDataType);
        var indexes = Explorer.Rows.OfType<IndexRow>().ToList();
        Assert.Equal("btree_index (id)", indexes[0].ShortDefinition);
        Assert.Equal("btree_index (id) INCLUDE (placed_at)", indexes[0].Definition);
        Assert.Equal("btree_index (placed_at) INCLUDE (id)", indexes[1].ShortDefinition);
    }

    [Fact]
    public async Task One_round_trip_reads_every_table_of_a_schema()
    {
        await StartAsync();
        await OpenAsync("sales");
        await OpenAsync("orders");
        await OpenAsync("customers");

        Assert.Equal(1, _h.Introspectors.Calls("detail:sales"));
    }

    [Fact]
    public async Task Permission_errors_show_inline_with_the_code_and_a_grant_hint()
    {
        await StartAsync();
        Explorer.Expand(Explorer.Rows.OfType<SchemaRow>().First(s => s.Name == "audit"));

        await _ui.UntilAsync(() => Explorer.Rows.OfType<ExplorerErrorRow>().Any());
        var error = Explorer.Rows.OfType<ExplorerErrorRow>().Single();
        Assert.Equal("42501 insufficient_privilege: permission denied for schema audit", error.Summary);
        Assert.Equal("GRANT USAGE ON SCHEMA audit TO stoat_reader;", error.Hint);
        Assert.True(error.IsSelectable); // Reachable from the keyboard: Enter retries.

        Explorer.ToggleDetails(error);
        Assert.True(error.IsDetailsOpen);
        Assert.Equal("Hide details", error.DetailsLabel);
    }

    [Fact]
    public async Task Delete_f2_and_shift_enter_act_on_the_selected_row()
    {
        await StartAsync(activate: false);
        var edited = new List<Guid>();
        _h.Main.Connections.EditRequested += (_, c) => edited.Add(c.Id);

        Explorer.Selected = Explorer.Rows[0];
        Assert.True(Explorer.EditSelected());
        Assert.Single(edited);

        Assert.True(Explorer.DeleteSelected());
        var item = ((ConnectionRow)Explorer.Rows[0]).Item;
        Assert.True(item.IsConfirmingDelete);
        Assert.False(Explorer.DeleteSelected()); // Already asking: Delete never confirms by itself.
        Assert.Equal(2, _h.Main.Connections.Items.Count);

        Assert.False(Explorer.ToggleSelectedDetails()); // Not an error row.
    }

    [Fact]
    public async Task Shift_enter_toggles_error_details()
    {
        await StartAsync();
        Explorer.Expand(Explorer.Rows.OfType<SchemaRow>().First(s => s.Name == "audit"));
        await _ui.UntilAsync(() => Explorer.Rows.OfType<ExplorerErrorRow>().Any());
        var error = Explorer.Rows.OfType<ExplorerErrorRow>().Single();

        Explorer.Selected = error;
        Assert.False(Explorer.DeleteSelected());
        Assert.False(Explorer.EditSelected());
        Assert.True(Explorer.ToggleSelectedDetails());
        Assert.True(error.IsDetailsOpen);
    }

    [Fact]
    public async Task Retry_loads_a_failed_node_again()
    {
        await StartAsync();
        var failure = FakeIntrospectorFactory.PermissionDenied("sales");
        _h.Introspectors.Failures["tables:sales"] = failure;
        Explorer.Expand(Explorer.Rows.OfType<SchemaRow>().Last());
        await _ui.UntilAsync(() => Explorer.Rows.OfType<ExplorerErrorRow>().Any());

        _h.Introspectors.Failures.Clear();
        Explorer.Activate(Explorer.Rows.OfType<ExplorerErrorRow>().Single()); // Enter on the error row.

        await _ui.UntilAsync(() => Explorer.Rows.OfType<TableRow>().Any());
        Assert.Empty(Explorer.Rows.OfType<ExplorerErrorRow>());
    }

    [Fact]
    public async Task An_expired_sso_session_points_to_the_sign_in_bar_and_retries_after_sign_in()
    {
        await StartAsync(activate: false);
        _h.Introspectors.Failures["schemas"] = new AuthException(AuthFailureKind.SsoExpired, "SsoTokenExpired", "The SSO session for acme-prod has expired.");
        Explorer.Expand(Explorer.Rows[0]);
        await _ui.UntilAsync(() => Explorer.Rows.OfType<ExplorerErrorRow>().Any());
        Assert.Equal("Sign in from the bar at the bottom of the window, then retry.", Explorer.Rows.OfType<ExplorerErrorRow>().Single().Hint);

        _h.Introspectors.Failures.Clear();
        Explorer.RetryFailed();

        await _ui.UntilAsync(() => Explorer.Rows.OfType<SchemaRow>().Any());
    }

    [Fact]
    public async Task Empty_schemas_say_so()
    {
        await StartAsync();
        await OpenAsync("public");

        Assert.Contains("No tables", Texts());
    }

    [Fact]
    public async Task Keyboard_moves_opens_closes_and_goes_to_the_parent()
    {
        await StartAsync();
        Explorer.SelectFirst();
        Assert.Equal("orders-dev", Name(Explorer.Selected));

        Explorer.MoveSelection(3);
        Assert.Equal("sales", Name(Explorer.Selected));

        Explorer.ExpandOrEnter(); // Right opens.
        await _ui.UntilAsync(() => Explorer.Rows.OfType<TableRow>().Any());
        Assert.Equal("sales", Name(Explorer.Selected));

        Explorer.ExpandOrEnter(); // Right again enters.
        Assert.Equal("customers", Name(Explorer.Selected));

        Explorer.CollapseOrParent(); // Left on a closed node goes to the parent.
        Assert.Equal("sales", Name(Explorer.Selected));

        Explorer.CollapseOrParent(); // Left on an open node closes it.
        Assert.DoesNotContain("customers", Texts());

        Explorer.SelectLast();
        Assert.Equal("orders-prod", Name(Explorer.Selected));
        Explorer.MoveSelection(1);
        Assert.Equal("orders-prod", Name(Explorer.Selected));
    }

    [Fact]
    public async Task Up_and_down_skip_status_rows()
    {
        await StartAsync();
        _h.Introspectors.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Explorer.Expand(Explorer.Rows.OfType<SchemaRow>().Last());
        Assert.Contains("Introspecting…", Texts());

        Explorer.MoveSelection(1);

        Assert.Equal("orders-prod", Name(Explorer.Selected));
        _h.Introspectors.Gate.SetResult();
    }

    [Fact]
    public async Task Enter_on_a_table_opens_a_tab_with_a_bounded_select()
    {
        await StartAsync();
        await OpenAsync("sales");
        Explorer.Selected = Explorer.Rows.OfType<TableRow>().Single(t => t.Name == "orders");

        Explorer.Activate(null);

        var tab = Assert.Single(_h.Main.Queries.Tabs);
        Assert.Same(tab, _h.Main.Queries.Selected);
        Assert.Equal("orders", tab.Title);
        Assert.Equal("SELECT *\nFROM sales.orders\nLIMIT 100;\n", tab.Sql);
        Assert.Equal("orders-dev", tab.Connection!.Name);
        Assert.True(tab.IsDev);
    }

    [Fact]
    public async Task Enter_on_other_nodes_opens_and_closes_them()
    {
        await StartAsync();
        var sales = Explorer.Rows.OfType<SchemaRow>().Last();

        Explorer.Activate(sales);
        await _ui.UntilAsync(() => Explorer.Rows.OfType<TableRow>().Any());
        Explorer.Activate(Explorer.Rows.OfType<SchemaRow>().Last());

        Assert.Empty(Explorer.Rows.OfType<TableRow>());
        Assert.Empty(_h.Main.Queries.Tabs);
    }

    [Fact]
    public async Task Filter_flattens_to_matching_tables_and_columns_across_the_catalogue()
    {
        await StartAsync();

        Explorer.FilterText = "cust";
        await _ui.UntilAsync(() => Explorer.FilterLoadTask.IsCompleted && !Texts().Contains("Introspecting…"));

        Assert.Equal(["orders-dev", "sales", "customers", "orders", "customer_id"], Texts());
        var table = Explorer.Rows.OfType<TableRow>().First();
        Assert.Equal(("", "cust", "omers"), (table.NameBefore, table.NameMatch, table.NameAfter));
        var column = Explorer.Rows.OfType<ColumnRow>().Single();
        Assert.Equal("cust", column.NameMatch);

        // Introspected in the background: every table in one round trip, then each readable schema's columns.
        Assert.Equal(1, _h.Introspectors.Calls("tables:*"));
        Assert.Equal(1, _h.Introspectors.Calls("detail:sales"));
        Assert.Equal(0, _h.Introspectors.Calls("detail:audit"));

        Explorer.FilterText = string.Empty;
        Assert.Equal(["orders-dev", "audit", "public", "sales", "orders-prod"], Texts());
    }

    [Theory]
    [InlineData("les.ord")]
    [InlineData("SALES.ORDERS")]
    [InlineData("s.o")]
    public async Task Filter_matches_across_the_schema_and_table_separator(string filter)
    {
        await StartAsync();

        Explorer.FilterText = filter;
        await _ui.UntilAsync(() => Explorer.FilterLoadTask.IsCompleted && !Texts().Contains("Introspecting…"));

        Assert.Contains("orders", Texts());
    }

    [Fact]
    public async Task A_filter_without_matches_shows_nothing()
    {
        await StartAsync();

        Explorer.FilterText = "nothing_like_this";
        await _ui.UntilAsync(() => Explorer.FilterLoadTask.IsCompleted && Explorer.Rows.Count == 0);
    }

    [Fact]
    public async Task Refresh_reloads_what_was_introspected()
    {
        await StartAsync();
        await OpenAsync("sales");
        _h.Introspectors.Tables["sales"].Add(new TableSummary("sales", "refunds", TableKind.Table, null));

        _h.Main.Explorer.Refresh();
        await Explorer.RefreshTask;
        await _ui.UntilAsync(() => Texts().Contains("refunds"));

        Assert.False(Explorer.IsRefreshing);
        Assert.Equal(2, _h.Introspectors.Calls("tables:sales"));
    }

    [Fact]
    public async Task Collapse_all_closes_every_node()
    {
        await StartAsync();
        await OpenAsync("sales");

        Explorer.CollapseAll();

        Assert.Equal(["orders-dev", "orders-prod"], Texts());
    }

    [Fact]
    public async Task Deleting_a_connection_removes_it_and_its_catalogue()
    {
        await StartAsync();
        var item = _h.Main.Connections.Items[0];

        item.RequestDeleteCommand.Execute(null);
        Assert.IsType<DeleteConfirmRow>(Explorer.Rows[1]);
        await item.ConfirmDeleteCommand.ExecuteAsync(null);
        _ui.Drain();

        Assert.Equal(["orders-prod"], Texts());
        Assert.Null(_h.Get<SchemaCatalogs>().Find(item.Connection.Id));
    }

    [Fact]
    public async Task A_closed_tab_selects_its_neighbour()
    {
        await StartAsync();
        await OpenAsync("sales");
        var tables = Explorer.Rows.OfType<TableRow>().ToList();
        Explorer.Activate(tables[0]);
        Explorer.Activate(tables[1]);
        var queries = _h.Main.Queries;

        queries.Close(queries.Tabs[1]);

        Assert.Same(queries.Tabs[0], queries.Selected);
        Assert.True(queries.Tabs[0].IsSelected);
        queries.Close(queries.Tabs[0]);
        Assert.False(queries.HasTabs);
    }

    [Theory]
    [InlineData("sales", "orders", "sales.orders")]
    [InlineData("Sales", "order items", "\"Sales\".\"order items\"")]
    [InlineData("public", "user", "public.\"user\"")]
    public void Opened_tables_quote_identifiers_only_where_needed(string schema, string table, string expected)
    {
        var sql = QueryTabsViewModel.SelectSql(new TableSummary(schema, table, TableKind.Table, null));
        Assert.Equal($"SELECT *\nFROM {expected}\nLIMIT 100;\n", sql);
    }

    [Fact]
    public async Task Local_connections_and_discovered_containers_appear_in_a_separate_section()
    {
        await StartAsync(activate: false);

        // Pure DSQL: no section headers.
        Assert.Empty(Explorer.Rows.OfType<ExplorerSectionHeaderRow>());

        var discovered = new DockerPostgresContainer("c1", "local-pg", "postgres:16", "localhost", 5433, "appdb", "postgres", TrustAuth: false);
        Explorer.SetDiscoveredDocker([discovered]);

        Assert.Equal(["Aurora DSQL", "Local PostgreSQL"], Explorer.Rows.OfType<ExplorerSectionHeaderRow>().Select(h => h.Title));
        var row = Assert.Single(Explorer.Rows.OfType<DiscoveredDockerRow>());
        Assert.Equal("local-pg", row.Name);

        DockerPostgresContainer? requested = null;
        Explorer.DockerContainerRequested += (_, c) => requested = c;
        Explorer.Activate(row);
        Assert.Equal(discovered, requested);

        // Once saved, the container appears as a ConnectionRow and the unsaved discovered row disappears.
        await _h.Main.Connections.SaveAsync(ConnectionProfile.CreateLocalPostgres(EnvironmentKind.Dev, "localhost", 5433, "appdb", "postgres", "local-pg"));
        Assert.Empty(Explorer.Rows.OfType<DiscoveredDockerRow>());
        Assert.Contains(Explorer.Rows.OfType<ConnectionRow>(), c => c.Name == "local-pg" && c.Item.IsLocalPostgres);
        Assert.Equal(["Aurora DSQL", "Local PostgreSQL"], Explorer.Rows.OfType<ExplorerSectionHeaderRow>().Select(h => h.Title));
    }

    private static string? Name(ExplorerRow? row) => row switch
    {
        NamedExplorerRow n => n.Name,
        ExplorerMessageRow m => m.Text,
        _ => row?.Key,
    };

    private List<string?> Texts() => [.. Explorer.Rows.Where(r => r is not IndexFolderRow).Select(Name)];

    /// <summary>Loads two saved connections and, unless told otherwise, opens the first with its schemas listed.</summary>
    private async Task StartAsync(bool activate = true)
    {
        _h.Store.Saved.Add(Sample.Connection("orders-dev", EnvironmentKind.Dev, profile: "acme-dev", cluster: "devcluster"));
        _h.Store.Saved.Add(Sample.Connection("orders-prod", EnvironmentKind.Prod));
        await _h.Main.InitializeAsync(TestContext.Current.CancellationToken);
        _ui.Drain();
        if (activate)
        {
            Explorer.Expand(Explorer.Rows[0]);
            await _ui.UntilAsync(() => Explorer.Rows.OfType<SchemaRow>().Any());
        }
    }

    /// <summary>Opens the schema or table named <paramref name="name"/> and waits for its children.</summary>
    private async Task OpenAsync(string name)
    {
        var row = Explorer.Rows.OfType<NamedExplorerRow>().First(r => r.Name == name && r.IsExpandable);
        Explorer.Expand(row);
        await _ui.UntilAsync(() =>
            !Explorer.Rows.OfType<ExplorerMessageRow>().Any(m => m.IsLoading)
            && Explorer.Rows.FirstOrDefault(r => r.Key == row.Key) is { IsExpanded: true });
    }
}
