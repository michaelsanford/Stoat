using System.Globalization;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using Stoat.Core.Connections;
using Stoat.Core.Schema;

namespace Stoat.App.ViewModels;

/// <summary>
/// One visible line of the explorer tree. The tree is shown as a flat list of the rows that are visible, rebuilt when
/// a node opens or closes, the catalogue changes or the filter changes, so it can be virtualised.
/// </summary>
public abstract partial class ExplorerRow : ObservableObject
{
    /// <summary>Indent per tree level, in pixels.</summary>
    public const double IndentStep = 12;

    protected ExplorerRow(string key, int depth, string? parentKey)
    {
        Key = key;
        Depth = depth;
        ParentKey = parentKey;
    }

    /// <summary>Stable identity, e.g. <c>c:{id}/s:sales/t:orders</c>; selection and open state survive rebuilds by key.</summary>
    public string Key { get; }

    /// <summary>0 for connections, 1 for schemas, and so on.</summary>
    public int Depth { get; }

    /// <summary>The parent row's key, for Left.</summary>
    public string? ParentKey { get; }

    /// <summary>Left padding for the tree level.</summary>
    public Thickness Indent => new(4 + (Depth * IndentStep), 0, 8, 0);

    /// <summary>Has children that open with Right, a click on the chevron or a double-click.</summary>
    public virtual bool IsExpandable => false;

    /// <summary>Open (children shown).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SpokenName))]
    public partial bool IsExpanded { get; set; }

    /// <summary>Whether Up/Down stop on this row.</summary>
    public virtual bool IsSelectable => true;

    /// <summary>What the row is, without its place in the tree.</summary>
    public abstract string AutomationName { get; }

    /// <summary>What a key does on this row, read after its state; null when there is nothing to add.</summary>
    public virtual string? KeyHint => null;

    /// <summary>
    /// The row's focusable container's name: what it is, then its tree state and level, then its key hint, e.g.
    /// "Schema sales, 3 tables, expanded, level 2".
    /// </summary>
    public string SpokenName =>
        AutomationName
        + (IsExpandable ? (IsExpanded ? ", expanded" : ", collapsed") : string.Empty)
        + ", level " + (Depth + 1).ToString(CultureInfo.InvariantCulture)
        + (KeyHint is { Length: > 0 } hint ? ". " + hint : string.Empty);
}

/// <summary>A row whose name can be highlighted by the filter.</summary>
public abstract class NamedExplorerRow : ExplorerRow
{
    protected NamedExplorerRow(string key, int depth, string? parentKey, string name, string? filter)
        : base(key, depth, parentKey)
    {
        Name = name;
        var at = string.IsNullOrEmpty(filter) ? -1 : name.IndexOf(filter, StringComparison.OrdinalIgnoreCase);
        (NameBefore, NameMatch, NameAfter) = at < 0
            ? (name, string.Empty, string.Empty)
            : (name[..at], name.Substring(at, filter!.Length), name[(at + filter.Length)..]);
    }

    public string Name { get; }

    /// <summary>The name before the filter match (the whole name without one).</summary>
    public string NameBefore { get; }

    /// <summary>The part of the name the filter matched, drawn highlighted.</summary>
    public string NameMatch { get; }

    public string NameAfter { get; }
}

/// <summary>A saved connection: the root of its cluster's catalogue.</summary>
public sealed class ConnectionRow(ConnectionItemViewModel item, string? filter)
    : NamedExplorerRow(KeyOf(item), 0, null, item.Name, filter)
{
    public ConnectionItemViewModel Item { get; } = item;

    public override bool IsExpandable => true;

    public override string AutomationName => Item.AutomationName;

    public static string KeyOf(ConnectionItemViewModel item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return "c:" + item.Connection.Id.ToString("N", CultureInfo.InvariantCulture);
    }
}

/// <summary>A schema with its table count, or a lock when the role has no USAGE on it.</summary>
public sealed class SchemaRow(string key, string parentKey, SchemaSummary schema, string? filter)
    : NamedExplorerRow(key, 1, parentKey, schema.Name, filter)
{
    public SchemaSummary Schema { get; } = schema;

    public override bool IsExpandable => true;

    public string CountText => Schema.TableCount.ToString("N0", CultureInfo.GetCultureInfo("en-CA"));

    public bool IsLocked => !Schema.HasUsage;

    public override string AutomationName =>
        $"Schema {Schema.Name}, " + (IsLocked ? "no access" : $"{CountText} {(Schema.TableCount == 1 ? "table" : "tables")}");
}

/// <summary>A table or view with its row estimate.</summary>
public sealed class TableRow(string key, string parentKey, TableSummary table, string? filter)
    : NamedExplorerRow(key, 2, parentKey, table.Name, filter)
{
    public TableSummary Table { get; } = table;

    public override bool IsExpandable => true;

    public bool IsView => Table.Kind == TableKind.View;

    /// <summary>"~62,410"; empty for views and tables never analysed.</summary>
    public string EstimateText => Table.RowEstimate is { } n ? "~" + n.ToString("N0", CultureInfo.GetCultureInfo("en-CA")) : string.Empty;

    public override string AutomationName =>
        $"{(IsView ? "View" : "Table")} {Table.Schema}.{Table.Name}"
        + (Table.RowEstimate is { } n ? $", about {n.ToString("N0", CultureInfo.GetCultureInfo("en-CA"))} rows" : string.Empty);

    public override string KeyHint => "Enter opens it in a new tab";
}

/// <summary>A column: type, PK / FK / UQ badges and "?" when nullable.</summary>
public sealed class ColumnRow(string key, string parentKey, ColumnInfo column, string? filter, int depth = 3)
    : NamedExplorerRow(key, depth, parentKey, column.Name, filter)
{
    public ColumnInfo Column { get; } = column;

    public bool IsPrimaryKey => Column.IsPrimaryKey;

    public bool IsForeignKey => Column.ForeignKey is not null;

    public bool IsUnique => Column.IsUnique;

    public bool IsPlain => !IsPrimaryKey && !IsForeignKey;

    public string? ForeignKeyToolTip => Column.ForeignKey is { } fk ? "→ " + fk : null;

    /// <summary>The short form shown in the tree, e.g. <c>varchar(36)</c>.</summary>
    public string DataType => TypeNames.Abbreviate(Column.DataType);

    /// <summary>The full type name, e.g. <c>character varying(36)</c>.</summary>
    public string FullDataType => Column.DataType;

    public bool IsNullable => Column.IsNullable;

    public override string AutomationName =>
        $"Column {Column.Name}, {Column.DataType}"
        + (IsPrimaryKey ? ", primary key" : string.Empty)
        + (Column.ForeignKey is { } fk ? $", references {fk}" : string.Empty)
        + (IsUnique ? ", unique" : string.Empty)
        + (IsNullable ? ", nullable" : ", not null");
}

/// <summary>The Indexes folder under a table.</summary>
public sealed class IndexFolderRow(string key, string parentKey, int count) : ExplorerRow(key, 3, parentKey)
{
    public int Count { get; } = count;

    public override bool IsExpandable => Count > 0;

    public override string AutomationName => $"Indexes, {Count}";
}

/// <summary>An index: unique badge and its definition.</summary>
public sealed class IndexRow(string key, string parentKey, IndexInfo index) : ExplorerRow(key, 4, parentKey)
{
    public IndexInfo Index { get; } = index;

    public string Name => Index.Name;

    public bool IsUnique => Index.IsUnique && !Index.IsPrimary;

    public bool IsPrimary => Index.IsPrimary;

    public string Definition => Index.Definition;

    /// <summary>
    /// The definition shown in the tree. A primary key's <c>INCLUDE</c> list is left out: on Aurora DSQL it names
    /// every other column of the table. The full definition is in the tooltip.
    /// </summary>
    public string ShortDefinition =>
        IsPrimary && Index.Definition.IndexOf(" INCLUDE (", StringComparison.Ordinal) is var at and > 0
            ? Index.Definition[..at]
            : Index.Definition;

    /// <summary>An asynchronous build is still running.</summary>
    public bool IsBuilding => !Index.IsValid;

    public override string AutomationName =>
        $"Index {Index.Name}" + (IsPrimary ? ", primary key" : IsUnique ? ", unique" : string.Empty)
        + (IsBuilding ? ", building" : string.Empty) + $", {Index.Definition}";
}

/// <summary>What a status row says.</summary>
public enum ExplorerMessageKind
{
    /// <summary>"Introspecting…" with a spinner.</summary>
    Loading,

    /// <summary>"No tables" and similar.</summary>
    Empty,
}

/// <summary>An italic, muted status line: introspection in progress or an empty level.</summary>
public sealed class ExplorerMessageRow(string key, int depth, string parentKey, ExplorerMessageKind kind, string text)
    : ExplorerRow(key, depth, parentKey)
{
    public ExplorerMessageKind Kind { get; } = kind;

    public string Text { get; } = text;

    public bool IsLoading => Kind == ExplorerMessageKind.Loading;

    public override bool IsSelectable => false;

    public override string AutomationName => Text;
}

/// <summary>
/// A failed load, inline in <c>status-error</c> with its real code; "Details" shows the server's message and hint,
/// "Retry" (or Enter) loads again. Never a dialog.
/// </summary>
public sealed partial class ExplorerErrorRow(string key, int depth, string parentKey, string code, string message, string? hint)
    : ExplorerRow(key, depth, parentKey)
{
    /// <summary>"42501 insufficient_privilege", "SsoTokenExpired", ….</summary>
    public string Code { get; } = code;

    public string Message { get; } = message;

    public string? Hint { get; } = hint;

    public bool HasHint => !string.IsNullOrWhiteSpace(Hint);

    /// <summary>"42501 insufficient_privilege: permission denied for schema audit".</summary>
    public string Summary => $"{Code}: {Message}";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailsLabel))]
    public partial bool IsDetailsOpen { get; set; }

    public string DetailsLabel => IsDetailsOpen ? "Hide details" : "Details";

    public override string AutomationName => Summary;
}

/// <summary>Inline delete confirmation under a connection: repeats the verb, never a dialog.</summary>
public sealed class DeleteConfirmRow(ConnectionItemViewModel item)
    : ExplorerRow(ConnectionRow.KeyOf(item) + "/delete", 1, ConnectionRow.KeyOf(item))
{
    public ConnectionItemViewModel Item { get; } = item;

    public override bool IsSelectable => false;

    public override string AutomationName => Item.DeletePrompt;
}

/// <summary>A section caption separating the Aurora DSQL and Local PostgreSQL trees in the explorer.</summary>
public sealed class ExplorerSectionHeaderRow(string key, string title) : ExplorerRow(key, 0, null)
{
    public string Title { get; } = title;

    public override bool IsSelectable => false;

    public override string AutomationName => Title;
}

/// <summary>A running local Docker PostgreSQL container that has not yet been saved as a connection.</summary>
public sealed class DiscoveredDockerRow(DockerPostgresContainer container, string? filter)
    : NamedExplorerRow("docker:" + container.ContainerId, 0, null, container.ContainerName, filter)
{
    public DockerPostgresContainer Container { get; } = container;

    public string Detail => $"{Container.Host}:{Container.Port} · {Container.Database}";

    public string ToolTip => Container.TrustAuth ? $"{Container.Image} · trust auth" : Container.Image;

    public override string AutomationName =>
        $"Discovered local PostgreSQL {Container.ContainerName}, {Container.Host}:{Container.Port}, database {Container.Database}";

    public override string KeyHint => "Enter opens the new connection dialog";
}
