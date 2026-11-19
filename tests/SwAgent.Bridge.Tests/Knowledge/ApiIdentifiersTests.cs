using SwAgent.Bridge.Knowledge;
using Xunit;

namespace SwAgent.Bridge.Tests.Knowledge;

public sealed class ApiIdentifiersTests
{
    private static readonly (string Name, string[] Interfaces, string[] Members)[] Rows =
    [
        ("a", ["IModelDoc2"], ["GetTitle"]),
        ("b", [], ["GetTitle"]),
        ("c", [], ["IDrawingDoc.GetTitle", "IModelDoc2.Save3"]),
        ("d", [], ["GetTitle2"]),
        ("e", ["IModelDoc2"], ["Save3"]),
        ("f", ["IView"], ["INote.GetNext", "GetNextView"]),
        ("g", ["IVertex", "IRefPoint"], ["GetPoint"]),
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
    [InlineData("IView.GetNext", "f", true)]
    [InlineData("INote.GetNext", "f", false)]
    [InlineData("IView.GetNextView", "f", false)]
    [InlineData("IRefPoint.GetPoint", "g", false)]
    [InlineData("IFace2.GetPoint", "g", true)]
    public void A_named_interface_narrows_to_the_rows_carrying_it_when_there_are_any(string query, string expected, bool unmatched)
    {
        Assert.True(ApiIdentifiers.TryParseMemberQuery(query, out var name));
        var match = ApiIdentifiers.Match(Rows, name, r => [.. r.Members.Select(ApiName.FromTag)], r => r.Interfaces);
        Assert.Equal(expected, string.Join(' ', match.Rows.Select(r => r.Name)));
        Assert.Equal(unmatched, match.InterfaceUnmatched);
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("IFace2", "IFace2")]
    [InlineData("IVertex, IRefPoint", "IVertex IRefPoint")]
    [InlineData("IEdge, ISketchSegment", "IEdge ISketchSegment")]
    [InlineData("IRefPlane feature", "IRefPlane")]
    [InlineData("IView (from IModelDoc2.ActiveView)", "IView")]
    [InlineData("the face (IFace2)", "")]
    [InlineData("Interior, Index, swDocPART, IModelDoc2.Extension", "")]
    public void The_interfaces_of_an_On_cell_are_its_I_names_before_any_parenthesis(string? on, string names) =>
        Assert.Equal(names, string.Join(' ', ApiIdentifiers.InterfaceNames(on)));

    [Fact]
    public void The_note_names_the_interface_and_the_member() =>
        Assert.Equal(
            "no row names IPartDoc; rows for GetTitle on other or unnamed interfaces",
            ApiIdentifiers.InterfaceUnmatchedNote(new ApiName("IPartDoc", "GetTitle")));
}
