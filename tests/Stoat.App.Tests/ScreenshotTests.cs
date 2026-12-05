using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Stoat.App.Services;
using Stoat.App.Tests.Fakes;
using Stoat.App.Themes;
using Stoat.App.ViewModels;
using Stoat.Core.Auth;
using Stoat.Core.Connections;
using static Stoat.App.Tests.UiTestHelpers;

namespace Stoat.App.Tests;

/// <summary>
/// Renders the main window with Skia at 1280 by 760. Always checks that a frame renders; writes PNGs only when
/// STOAT_SHOTS_DIR names a folder, for side-by-side review against design/screenshots.
/// </summary>
public sealed class ScreenshotTests
{
    public const string ShotsDirVariable = "STOAT_SHOTS_DIR";

    public static TheoryData<string> ThemeIds() => new(StoatThemes.All.Select(t => t.Id));

    /// <summary>The two themes the design screenshots cover.</summary>
    public static TheoryData<string> ReferenceThemeIds() => new(StoatThemes.Campbell.Id, StoatThemes.CampbellLight.Id);

    [AvaloniaTheory]
    [Trait("Category", "Screenshot")]
    [MemberData(nameof(ThemeIds))]
    public void Main_window_renders(string themeId)
    {
        var theme = StoatThemes.FindOrDefault(themeId);
        var (window, harness) = ShowHarness(theme);
        using (harness)
        {
            Capture(window, $"AppShell-{theme.Id}");
        }
    }

    [AvaloniaTheory]
    [Trait("Category", "Screenshot")]
    [MemberData(nameof(ReferenceThemeIds))]
    public void Profile_switcher_open_renders(string themeId)
    {
        var theme = StoatThemes.FindOrDefault(themeId);
        var (window, harness) = ShowHarness(theme, h => h.Store.Saved.Add(Sample.Connection("orders-prod", EnvironmentKind.Prod)));
        using (harness)
        {
            var vm = harness.Main;
            vm.Connections.Activate(vm.Connections.Items[0]);
            harness.Sessions.Last!.Set(new TokenStatus(TokenState.Valid, Sample.Now.AddMinutes(12).AddSeconds(41), null));
            vm.Profiles.Open();
            vm.Profiles.SelectProfile(harness.Aws.Current.Find("acme-prod")!);
            Pump(vm.Profiles.ClusterLoadTask);
            PumpUntil(() => true);
            Capture(window, $"ProfileSwitcher-{theme.Id}");
        }
    }

    [AvaloniaTheory]
    [Trait("Category", "Screenshot")]
    [MemberData(nameof(ReferenceThemeIds))]
    public void Connection_form_with_error_renders(string themeId)
    {
        var theme = StoatThemes.FindOrDefault(themeId);
        var (window, harness) = ShowHarness(theme, h =>
        {
            h.Store.Saved.Add(Sample.Connection("orders-prod (read)", EnvironmentKind.Prod));
            h.Catalog.Clusters["acme-prod/us-east-1"] = [Sample.OrdersProd, Sample.Analytics];
            h.Validator.Rule = (c, others) => others.Any(o => o.Name == c.Name)
                ? [new FieldError(ConnectionFields.Name, "A connection with this name exists")]
                : [];
        });
        using (harness)
        {
            var vm = harness.Main;
            vm.NewConnection();
            var form = vm.Dialog!;
            Pump(form.ClusterLoadTask);
            form.SelectedClusterOption = form.ClusterOptions[0];
            form.Name = "orders-prod (read)";
            form.IsProd = true;
            form.SelectedRole = form.RoleOptions[1];
            form.CustomRole = "stoat_reader";
            form.Save();
            PumpUntil(() => true);
            Assert.True(form.HasNameError);
            Capture(window, $"ConnectionForm-{theme.Id}");
        }
    }

    [AvaloniaTheory]
    [Trait("Category", "Screenshot")]
    [MemberData(nameof(ReferenceThemeIds))]
    public void Auth_banner_expiring_renders(string themeId)
    {
        RenderBanner(themeId, "AuthStatus-expiring", (_, s) =>
            s.Set(new TokenStatus(TokenState.Expiring, Sample.Now.AddMinutes(2).AddSeconds(41), new AuthException(AuthFailureKind.SsoExpired, "UnauthorizedException", "Session token not found or invalid"))));
    }

    [AvaloniaTheory]
    [Trait("Category", "Screenshot")]
    [MemberData(nameof(ReferenceThemeIds))]
    public void Auth_banner_sso_expired_renders(string themeId)
    {
        RenderBanner(themeId, "AuthStatus-sso-expired", (_, s) => s.Set(new TokenStatus(TokenState.SsoExpired, null, null)));
    }

    [AvaloniaTheory]
    [Trait("Category", "Screenshot")]
    [MemberData(nameof(ReferenceThemeIds))]
    public void Auth_banner_sso_sign_in_renders(string themeId)
    {
        RenderBanner(themeId, "AuthStatus-sso-sign-in", (h, s) =>
        {
            s.Set(new TokenStatus(TokenState.SsoExpired, null, null));
            PumpUntil(() => true);
            _ = h.Main.Auth.SignIn();
            PumpUntil(() => h.Main.Auth.Prompt.IsVisible);
        });
    }

    [AvaloniaTheory]
    [Trait("Category", "Screenshot")]
    [MemberData(nameof(ReferenceThemeIds))]
    public void Zero_config_sso_sign_in_renders(string themeId)
    {
        var theme = StoatThemes.FindOrDefault(themeId);
        var (window, harness) = ShowHarness(theme, h => h.Catalog.Failures["acme-prod/us-east-1"] = new AuthException(
            AuthFailureKind.SsoExpired, "SsoTokenExpired", "The SSO session for profile 'acme-prod' has expired. Sign in again with AWS SSO."));
        using (harness)
        {
            var vm = harness.Main;
            vm.Profiles.SetHidden("sandbox", hidden: true);
            vm.Profiles.ShowHidden = true;
            vm.Profiles.SelectProfile(harness.Aws.Current.Find("acme-prod")!);
            Pump(vm.Profiles.ClusterLoadTask);
            PumpUntil(() => vm.Auth.Prompt.IsVisible);
            Capture(window, $"ZeroConfig-sso-sign-in-{theme.Id}");
            vm.Auth.CancelSignIn();
        }
    }

    [AvaloniaTheory]
    [Trait("Category", "Screenshot")]
    [MemberData(nameof(ReferenceThemeIds))]
    public void Cluster_arn_in_the_connection_form_renders(string themeId)
    {
        var theme = StoatThemes.FindOrDefault(themeId);
        var (window, harness) = ShowHarness(theme);
        using (harness)
        {
            var vm = harness.Main;
            vm.NewConnection();
            var form = vm.Dialog!;
            form.ArnText = "arn:aws:dsql:eu-west-1:999999999999:cluster/ext1abcdefghijklmnopqrstuv";
            Pump(form.ClusterLoadTask);
            PumpUntil(() => true);
            Capture(window, $"ClusterArn-form-{theme.Id}");
        }
    }

    [AvaloniaTheory]
    [Trait("Category", "Screenshot")]
    [MemberData(nameof(ThemeIds))]
    public void Object_tree_renders(string themeId)
    {
        var theme = StoatThemes.FindOrDefault(themeId);
        var (window, harness) = ExplorerViewTests.ShowTree(theme);
        using (harness)
        {
            ExplorerViewTests.OpenOrders(harness);
            var vm = harness.Main.Explorer;
            vm.Expand(vm.Rows.OfType<IndexFolderRow>().Single());
            vm.Expand(vm.Rows.OfType<SchemaRow>().First(s => s.Name == "audit"));
            PumpUntil(() => vm.Rows.OfType<ExplorerErrorRow>().Any());
            vm.Activate(vm.Rows.OfType<TableRow>().Single(t => t.Name == "orders"));
            vm.Selected = vm.Rows.OfType<ColumnRow>().First();
            PumpUntil(() => true);
            Capture(window, $"ObjectTree-{theme.Id}");
        }
    }

    [AvaloniaTheory]
    [Trait("Category", "Screenshot")]
    [MemberData(nameof(ReferenceThemeIds))]
    public void Object_tree_filter_renders(string themeId)
    {
        var theme = StoatThemes.FindOrDefault(themeId);
        var (window, harness) = ExplorerViewTests.ShowTree(theme);
        using (harness)
        {
            var vm = harness.Main.Explorer;
            vm.Expand(vm.Rows[0]);
            PumpUntil(() => vm.Rows.OfType<SchemaRow>().Any());
            vm.FilterText = "cust";
            PumpUntil(() => vm.Rows.OfType<ColumnRow>().Any() && !vm.Rows.OfType<ExplorerMessageRow>().Any());
            Capture(window, $"ObjectTree-filter-{theme.Id}");
        }
    }

    public const string SampleQuery =
        "-- Top customers this quarter\nSELECT c.email,\n       count(*) AS orders,\n       sum(o.total) AS revenue\nFROM sales.orders o\n"
        + "JOIN sales.customers c ON c.id = o.customer_id\nWHERE o.placed_at >= date_trunc('quarter', now())\n  AND o.status <> 'refunded'\n"
        + "GROUP BY c.email\nORDER BY revenue DESC\nLIMIT 25;\n";

    [AvaloniaTheory]
    [Trait("Category", "Screenshot")]
    [MemberData(nameof(ThemeIds))]
    public void Editor_with_completion_renders(string themeId)
    {
        var theme = StoatThemes.FindOrDefault(themeId);
        var (window, harness) = ExplorerViewTests.ShowTree(theme);
        using (harness)
        {
            ExplorerViewTests.OpenOrders(harness);
            var vm = harness.Main;
            var tab = vm.Queries.OpenTable(vm.Connections.Active!.Connection, new Stoat.Core.Schema.TableSummary("sales", "orders", Stoat.Core.Schema.TableKind.Table, 62410));
            vm.Queries.NewTab(vm.Connections.Active!.Connection);
            var query = vm.Queries.Selected!;
            query.Sql = SampleQuery;
            query.ErrorLine = 8;
            tab.Sql += "-- edited";
            vm.Queries.NewTab(vm.Connections.Active!.Connection);
            vm.Queries.Select(query);
            PumpUntil(() => true);

            var editor = Find<Stoat.App.Views.SqlEditorView>(window, "SqlEditor").TextEditor;
            var caret = SampleQuery.IndexOf("o.status", StringComparison.Ordinal) + 2;
            editor.CaretOffset = caret;
            editor.TextArea.Focus();
            vm.Queries.Completion.Request(query.Connection, SampleQuery, caret, explicitRequest: true);
            PumpUntil(() => vm.Queries.Completion.HasItems && !vm.Queries.Completion.IsIntrospecting);
            PumpUntil(() => true);
            Capture(window, $"Editor-completion-{theme.Id}");
        }
    }

    [AvaloniaTheory]
    [Trait("Category", "Screenshot")]
    [MemberData(nameof(ReferenceThemeIds))]
    public void Command_palette_renders(string themeId) => RenderPalette(themeId, string.Empty, "CommandPalette");

    [AvaloniaTheory]
    [Trait("Category", "Screenshot")]
    [MemberData(nameof(ReferenceThemeIds))]
    public void Command_palette_objects_render(string themeId) => RenderPalette(themeId, "@ord", "CommandPalette-objects");

    private static void RenderPalette(string themeId, string query, string name)
    {
        var theme = StoatThemes.FindOrDefault(themeId);
        var (window, harness) = ExplorerViewTests.ShowTree(theme);
        using (harness)
        {
            ExplorerViewTests.OpenOrders(harness);
            var vm = harness.Main;
            vm.Queries.NewTab(vm.Connections.Active!.Connection).Sql = SampleQuery;
            vm.OpenCommandPaletteCommand.Execute(null);
            vm.Palette.Query = query;
            PumpUntil(() => vm.Palette.Rows.Count > 2);
            Capture(window, $"{name}-{theme.Id}");
        }
    }

    private static void RenderBanner(string themeId, string name, Action<TestHarness, FakeTokenSession> arrange)
    {
        var theme = StoatThemes.FindOrDefault(themeId);
        var (window, harness) = ShowHarness(theme, h => h.Store.Saved.Add(Sample.Connection("orders-prod", EnvironmentKind.Prod)));
        using (harness)
        {
            var vm = harness.Main;
            vm.Connections.Activate(vm.Connections.Items[0]);
            arrange(harness, harness.Sessions.Last!);
            PumpUntil(() => vm.Auth.IsBannerVisible);
            Capture(window, $"{name}-{theme.Id}");
            vm.Auth.CancelSignIn();
        }
    }

    private static void Capture(Window window, string name)
    {
        try
        {
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            Assert.Equal(1280, frame.PixelSize.Width / frame.Dpi.X * 96, 0.5);
            Assert.Equal(760, frame.PixelSize.Height / frame.Dpi.Y * 96, 0.5);

            var dir = Environment.GetEnvironmentVariable(ShotsDirVariable);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
                frame.Save(Path.Combine(dir, $"{name}.png"), new PngBitmapEncoderOptions());
            }
        }
        finally
        {
            window.Close();
        }
    }
}
