using SwAgent.Bridge.Knowledge;
using Xunit;

namespace SwAgent.Bridge.Tests.Knowledge;

public sealed class ApiIdentifiersTests
{
    private static readonly (string Name, string? Interface, string[] Members)[] Rows =
    [
        ("a", "IModelDoc2", ["GetTitle"]),
        ("b", null, ["GetTitle"]),
        ("c", null, ["IDrawingDoc.GetTitle", "IModelDoc2.Save3"]),
        ("d", null, ["GetTitle2"]),
        ("e", "IModelDoc2", ["Save3"]),
    ];

    [Theory]
    [InlineData("GetTitle", null, "GetTitle")]
    [InlineData("IModelDoc2.GetTitle", "IModelDoc2", "GetTitle")]
    [InlineData("  `IModelDoc2.GetTitle` ", "IModelDoc2", "GetTitle")]
    [InlineData("_private2", null, "_private2")]
    public void A_member_query_is_a_member_or_Interface_dot_member(string text, string? iface, string member)
    {
        Assert.True(ApiIdentifiers.TryParseMemberQuery(text, out var parsed));
        Assert.Equal(new ApiName(iface, member), parsed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("a.b.c")]
    [InlineData("GetTitle()")]
    [InlineData("Get Title")]
    [InlineData("2GetTitle")]
    [InlineData("IModelDoc2.")]
    [InlineData(".GetTitle")]
    public void Anything_else_is_not_a_member_query(string? text) =>
        Assert.False(ApiIdentifiers.TryParseMemberQuery(text, out _));

    [Theory]
    [InlineData("SelectByID2", null, "SelectByID2")]
    [InlineData("IModelDocExtension.SelectByID2", "IModelDocExtension", "SelectByID2")]
    [InlineData("swconst.swDocumentTypes_e.swDocPART", "swconst.swDocumentTypes_e", "swDocPART")]
    public void A_tag_splits_at_its_last_dot(string tag, string? iface, string member)
    {
        Assert.Equal(new ApiName(iface, member), ApiName.FromTag(tag));
        Assert.Equal(tag, ApiName.FromTag(tag).ToString());
    }

    [Theory]
    [InlineData("GetTitle", "a b c", false)]
    [InlineData("gettitle", "a b c", false)]
    [InlineData("IModelDoc2.GetTitle", "a", false)]
    [InlineData("IDrawingDoc.GetTitle", "c", false)]
    [InlineData("idrawingdoc.gettitle", "c", false)]
    [InlineData("IPartDoc.GetTitle", "a b c", true)]
    [InlineData("IModelDoc2.Save3", "c e", false)]
    [InlineData("IDrawingDoc.Save3", "c e", true)]
    [InlineData("Title", "", false)]
    [InlineData("IModelDoc2.Title", "", false)]
    public void A_named_interface_narrows_to_the_rows_carrying_it_when_there_are_any(string query, string expected, bool unmatched)
    {
        Assert.True(ApiIdentifiers.TryParseMemberQuery(query, out var name));
        var match = ApiIdentifiers.Match(Rows, name, r => [.. r.Members.Select(ApiName.FromTag)], r => r.Interface);
        Assert.Equal(expected, string.Join(' ', match.Rows.Select(r => r.Name)));
        Assert.Equal(unmatched, match.InterfaceUnmatched);
    }

    [Fact]
    public void The_note_names_the_interface_and_the_member() =>
        Assert.Equal(
            "no row names IPartDoc; rows for GetTitle on other or unnamed interfaces",
            ApiIdentifiers.InterfaceUnmatchedNote(new ApiName("IPartDoc", "GetTitle")));
}
