using System.Text;
using Xunit;

namespace SourceConnector.OData.Tests;

public sealed class ODataModelTests
{
    private const string Document = """
        <edmx:Edmx Version="4.0" xmlns:edmx="http://docs.oasis-open.org/odata/ns/edmx"><edmx:DataServices>
          <Schema Namespace="Model" Alias="M" xmlns="http://docs.oasis-open.org/odata/ns/edm">
            <EnumType Name="Status"><Member Name="planned" /><Member Name="done" /></EnumType>
            <TypeDefinition Name="Code" UnderlyingType="Edm.String" />
            <EntityType Name="Record" Abstract="true">
              <Key><PropertyRef Name="Id" /></Key>
              <Property Name="Id" Type="Edm.Guid" Nullable="false" />
            </EntityType>
            <EntityType Name="Order" BaseType="M.Record">
              <Property Name="Status" Type="M.Status" />
              <Property Name="Code" Type="Model.Code" />
              <Property Name="Tags" Type="Collection(Edm.String)" />
              <Property Name="Photo" Type="Edm.Stream" />
            </EntityType>
            <EntityType Name="Stray" BaseType="Other.Missing" />
            <EntityContainer Name="Container">
              <EntitySet Name="Orders" EntityType="Model.Order" /><EntitySet Name="Strays" EntityType="Model.Stray" />
            </EntityContainer>
          </Schema>
        </edmx:DataServices></edmx:Edmx>
        """;

    [Fact]
    public void A_stream_is_no_column_since_no_row_holds_it() => Assert.DoesNotContain("Photo", Model().Set("Orders")!.Columns.Keys);

    private static ODataModel Model(string document = Document) => ODataModel.Read(new MemoryStream(Encoding.UTF8.GetBytes(document)));

    [Fact]
    public void A_set_has_the_columns_and_the_key_of_the_types_it_derives_from()
    {
        var set = Model().Set("Orders")!;

        Assert.Equal(["Id"], set.Key);
        Assert.Equal(["Code", "Id", "Status", "Tags"], set.Columns.Keys.Order());
    }

    [Fact]
    public void A_type_definition_is_the_type_it_stands_for_and_an_enumeration_names_its_members()
    {
        var columns = Model().Set("Orders")!.Columns;

        Assert.Equal("Edm.String", columns["Code"].Type);
        Assert.Equal("Model.Status'done'", columns["Status"].Literal("done"));
        Assert.Null(columns["Status"].Literal("done' or 'a' eq 'a"));
        Assert.Null(columns["Tags"].Literal("a"));
    }

    [Fact]
    public void What_the_model_does_not_have_and_what_it_does_not_describe_are_told_apart()
    {
        Assert.Null(Model().Set("Order"));
        Assert.Equal(SourceFailureKind.Unexpected, Assert.Throws<SourceFailureException>(() => Model().Set("Strays")).Kind);
        Assert.Equal(SourceFailureKind.Unexpected, Assert.Throws<SourceFailureException>(() => Model("{}")).Kind);
    }

    [Theory]
    [InlineData("Edm.String", "a")]
    [InlineData("Edm.Guid", "6f9619ff-8b86-d011-b42d-00cf4fc964ff")]
    [InlineData("Edm.Byte", "1")]
    [InlineData("Edm.SByte", "1")]
    [InlineData("Edm.Int16", "1")]
    [InlineData("Edm.Int32", "1")]
    [InlineData("Edm.Int64", "1")]
    [InlineData("Edm.Decimal", "1")]
    [InlineData("Edm.Double", "1")]
    [InlineData("Edm.Single", "1")]
    [InlineData("Edm.Boolean", "true")]
    [InlineData("Edm.Date", "2026-01-01")]
    [InlineData("Edm.TimeOfDay", "08:30:00")]
    [InlineData("Edm.DateTimeOffset", "2026-01-01T00:00:00Z")]
    [InlineData("Edm.Binary", null)]
    [InlineData("Edm.Duration", null)]
    [InlineData("Edm.Stream", null)]
    [InlineData("Collection(Edm.String)", null)]
    [InlineData("Model.Address", null)]
    public void A_type_is_told_as_other_exactly_when_no_value_of_it_is_compared(string type, string? value)
    {
        var column = new ODataColumn("c", type);

        Assert.Equal(value is null, column.Kind == SourceType.Other);
        Assert.Equal(value is null, column.Literal(value ?? "1") is null);
    }

    [Theory]
    [InlineData("Edm.String", "a' or 'b", "'a'' or ''b'")]
    [InlineData("Edm.Guid", "6F9619FF-8B86-D011-B42D-00CF4FC964FF", "6f9619ff-8b86-d011-b42d-00cf4fc964ff")]
    [InlineData("Edm.Guid", "1 or 1 eq 1", null)]
    [InlineData("Edm.Int32", "007", "7")]
    [InlineData("Edm.Int32", "2147483648", null)]
    [InlineData("Edm.Int64", "2147483648", "2147483648")]
    [InlineData("Edm.Decimal", "1.50", "1.50")]
    [InlineData("Edm.Decimal", "1,5", null)]
    [InlineData("Edm.Double", "NaN", null)]
    [InlineData("Edm.Boolean", "true", "true")]
    [InlineData("Edm.Boolean", "True", null)]
    [InlineData("Edm.Date", "2026-02-30", null)]
    [InlineData("Edm.DateTimeOffset", "2026-01-01T00:00:00+09:00", "2026-01-01T00:00:00+09:00")]
    [InlineData("Edm.DateTimeOffset", "2026-01-01T00:00:00", null)]
    [InlineData("Edm.TimeOfDay", "08:30:00.5", "08:30:00.5")]
    [InlineData("Edm.Binary", "AA==", null)]
    public void A_value_is_written_by_the_type_of_its_column_or_not_at_all(string type, string value, string? literal) =>
        Assert.Equal(literal, new ODataColumn("c", type).Literal(value));
}
