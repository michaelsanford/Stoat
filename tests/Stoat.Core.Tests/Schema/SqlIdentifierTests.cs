using Stoat.Core.Schema;

namespace Stoat.Core.Tests.Schema;

public sealed class SqlIdentifierTests
{
    [Theory]
    [InlineData("orders", "orders")]
    [InlineData("order_items", "order_items")]
    [InlineData("_tmp1", "_tmp1")]
    [InlineData("price$", "price$")]
    [InlineData("Orders", "\"Orders\"")]
    [InlineData("order items", "\"order items\"")]
    [InlineData("user", "\"user\"")]
    [InlineData("order", "\"order\"")]
    [InlineData("1st", "\"1st\"")]
    [InlineData("a\"b", "\"a\"\"b\"")]
    [InlineData("", "\"\"")]
    [InlineData("café", "\"café\"")]
    public void Quotes_only_when_needed(string identifier, string expected) =>
        Assert.Equal(expected, SqlIdentifier.Quote(identifier));

    [Fact]
    public void Qualified_table_names_quote_each_part()
    {
        Assert.Equal("sales.orders", new TableSummary("sales", "orders", TableKind.Table, 10).QualifiedName);
        Assert.Equal("\"Sales\".\"user\"", new TableSummary("Sales", "user", TableKind.Table, null).QualifiedName);
    }
}
