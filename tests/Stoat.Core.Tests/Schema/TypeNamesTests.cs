using Stoat.Core.Schema;

namespace Stoat.Core.Tests.Schema;

public sealed class TypeNamesTests
{
    [Theory]
    [InlineData("character varying(36)", "varchar(36)")]
    [InlineData("character varying", "varchar")]
    [InlineData("character(3)", "char(3)")]
    [InlineData("timestamp without time zone", "timestamp")]
    [InlineData("timestamp with time zone", "timestamptz")]
    [InlineData("timestamp(3) with time zone", "timestamptz(3)")]
    [InlineData("time(6) without time zone", "time(6)")]
    [InlineData("double precision", "float8")]
    [InlineData("character varying(36)[]", "varchar(36)[]")]
    [InlineData("bit varying(8)", "varbit(8)")]
    [InlineData("numeric(12,2)", "numeric(12,2)")]
    [InlineData("integer", "integer")]
    [InlineData("uuid", "uuid")]
    [InlineData("\"MyType\"", "\"MyType\"")]
    [InlineData("sales.money_amount", "sales.money_amount")]
    public void Short_forms(string full, string expected) => Assert.Equal(expected, TypeNames.Abbreviate(full));
}
