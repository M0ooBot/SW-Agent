using System.Reflection;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Host.Jobs;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class UncheckedDocumentAccessTests
{
    [Theory]
    // The active document.
    [InlineData("var d = (ModelDoc2)ctx.Sw.ActiveDoc;", "ActiveDoc")]
    [InlineData("var d = ctx.Sw.IActiveDoc;", "IActiveDoc")]
    [InlineData("var d = ctx.Sw.IActiveDoc2;", "IActiveDoc2")]
    [InlineData("var d = ((ISldWorks?)ctx.Sw)?.ActiveDoc;", "ActiveDoc")]
    [InlineData("var yes = ctx.Sw is { ActiveDoc: ModelDoc2 d };", "ActiveDoc")]
    [InlineData("var yes = ctx is { Sw.IActiveDoc2: { } d };", "IActiveDoc2")]
    [InlineData("var d = ctx.Sw.GetType().InvokeMember(\"ActiveDoc\", System.Reflection.BindingFlags.GetProperty, null, ctx.Sw, null);", "ActiveDoc")]
    [InlineData("var p = typeof(ISldWorks).GetProperty(\"ActiveDoc\");", "ActiveDoc")]
    [InlineData("var m = ctx.Sw.GetType().GetMethod(\"OpenDoc6\");", "OpenDoc6")]
    [InlineData("var m = typeof(ISldWorks)?.GetMethod(\"get_ActiveDoc\");", "ActiveDoc")]
    [InlineData("const string Name = \"ActiveDoc\"; var p = typeof(ISldWorks).GetProperty(Name);", "ActiveDoc")]
    [InlineData("void F() { const string name = \"IActiveDoc2\"; ctx.Sw.GetType().InvokeMember(name, flags, null, ctx.Sw, null); }", "IActiveDoc2")]
    // Activating.
    [InlineData("ctx.Sw.ActivateDoc3(t, false, 0, ref e);", "ActivateDoc3")]
    [InlineData("ctx.Sw.IActivateDoc2(t, false, ref e);", "IActivateDoc2")]
    [InlineData("window.Activate();", "Activate")]
    // Opening and reloading.
    [InlineData("ctx.Sw.OpenDoc6(p, 1, 0, \"\", ref e, ref w);", "OpenDoc6")]
    [InlineData("ctx.Sw.OpenDoc7(spec);", "OpenDoc7")]
    [InlineData("ctx.Sw.IOpenDocSilent(p, 1, ref e);", "IOpenDocSilent")]
    [InlineData("ctx.Sw?.LoadFile4(p, \"\", null, ref e);", "LoadFile4")]
    [InlineData("ctx.Sw.OpenModelConfiguration(p, c);", "OpenModelConfiguration")]
    [InlineData("assembly.OpenCompFile();", "OpenCompFile")]
    [InlineData("view.LoadModel();", "LoadModel")]
    [InlineData("ctx.Document.ReloadOrReplace(false, p, false);", "ReloadOrReplace")]
    // Creating.
    [InlineData("ctx.Sw.NewDocument(t, 0, 0, 0);", "NewDocument")]
    [InlineData("ctx.Sw.INewDocument2(t, 0, 0, 0);", "INewDocument2")]
    [InlineData("ctx.Sw.NewPart();", "NewPart")]
    [InlineData("ctx.Sw.INewAssembly();", "INewAssembly")]
    [InlineData("ctx.Sw.NewDrawing2(0, t, 0, 0, 0);", "NewDrawing2")]
    [InlineData("assembly.InsertNewPart2(face, ref name);", "InsertNewPart2")]
    [InlineData("part.MirrorPart2(false, 0, out var made);", "MirrorPart2")]
    // Macros and commands.
    [InlineData("ctx.Sw.RunMacro2(p, \"m\", \"main\", 0, out var e);", "RunMacro2")]
    [InlineData("ctx.Sw.RunAttachedMacro(a, b, c);", "RunAttachedMacro")]
    [InlineData("ctx.Sw.RunCommand(1, \"\");", "RunCommand")]
    public void A_named_member_is_found(string code, string member) =>
        Assert.Equal([member], UncheckedDocumentAccess.Find(code));

    [Theory]
    [InlineData("// ctx.Sw.ActiveDoc\n/* OpenDoc6 */ ctx.SetResult(1);")]
    [InlineData("ctx.SetResult(\"ActiveDoc and .OpenDoc6( are not used\");")]
    [InlineData("var activeDoc = ctx.Document; var ActiveDoc = activeDoc; ctx.SetResult(ActiveDoc.GetTitle() + activeDoc.GetPathName());")]
    [InlineData("string NewPart() => \"x\"; ctx.SetResult(new { ActiveDoc = NewPart() });")]
    // Ordinary reads: looking a declared document up by name, walking its features, and Kit's own checked opens.
    [InlineData("var d = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(path); var f = (Feature)d.FirstFeature(); f.GetNextFeature();")]
    [InlineData("var d = ctx.Sw.IGetOpenDocumentByName2(path); ctx.Sw.GetDocuments(); component.GetModelDoc2(); ctx.Sw.GetOpenDocSpec(p);")]
    [InlineData("Kit.Read.OpenDocuments(); Kit.Docs.ReadModel(ctx.Document!); ctx.SetResult(ctx.Document!.Extension.Document);")]
    [InlineData("target.InvokeMember(name, flags, null, ctx.Sw, null); ctx.SetResult(nameof(ctx));")]
    // A constant nobody hands to reflection, a variable that is no constant, and reflection on an ordinary member.
    [InlineData("const string Name = \"ActiveDoc\"; ctx.SetResult(Name); var p = type.GetProperty(\"Title\");")]
    [InlineData("var name = \"ActiveDoc\"; var p = type.GetProperty(name);")]
    public void Comments_strings_own_names_and_ordinary_reads_are_not(string code) =>
        Assert.Empty(UncheckedDocumentAccess.Find(code));

    [Fact]
    public void Members_are_listed_once_in_source_order() =>
        Assert.Equal(["ActiveDoc", "OpenDoc6"],
            UncheckedDocumentAccess.Find("var a = ctx.Sw.ActiveDoc; ctx.Sw.OpenDoc6(p); var b = ctx.Sw.ActiveDoc;"));

    // The names are the interop assembly's own: a new match (or one that stops matching) shows here.
    [Fact]
    public void The_interop_members_matched_are_exactly_these()
    {
        var members = typeof(ISldWorks).Assembly.GetExportedTypes().Where(type => type.IsInterface)
            .SelectMany(type => type.GetMethods())
            .Select(method => method.Name.StartsWith("get_", StringComparison.Ordinal) ? method.Name[4..] : method.Name)
            .ToHashSet(StringComparer.Ordinal);
        var matched = members.Where(name => UncheckedDocumentAccess.Find("x." + name + ";").Length > 0)
            .Order(StringComparer.Ordinal).ToArray();
        string[] expected =
        [
            "Activate", "ActivateDoc", "ActivateDoc2", "ActivateDoc3", "ActiveDoc", "CloseAndReopen", "CloseAndReopen2", "ComponentReload",
            "ComponentReload2", "FileReload", "IActivateDoc", "IActivateDoc2", "IActivateDoc3", "IActiveDoc", "IActiveDoc2",
            "IComponentReload2", "IComponentReload3", "INewAssembly", "INewDocument", "INewDocument2", "INewDrawing", "INewDrawing2",
            "INewPart", "IOpenDoc", "IOpenDoc2", "IOpenDoc3", "IOpenDoc4", "IOpenDoc5", "IOpenDocSilent", "InsertNewAssembly",
            "InsertNewPart", "InsertNewPart2", "InsertNewVirtualPart", "LoadFile", "LoadFile2", "LoadFile3", "LoadFile4", "LoadModel",
            "MirrorPart", "MirrorPart2", "NewAssembly", "NewDocument", "NewDrawing", "NewDrawing2", "NewPart", "OpenCompFile", "OpenDoc",
            "OpenDoc2", "OpenDoc3", "OpenDoc4", "OpenDoc6", "OpenDoc7", "OpenDocSilent", "OpenModelConfiguration", "ReloadOrReplace",
            "ReloadWithReferences", "RunAttachedMacro", "RunCommand", "RunMacro", "RunMacro2", "SelectiveOpen",
        ];
        // The build's interop may be an older release than the newest one the list was read from.
        Assert.Subset(new HashSet<string> { "ReloadWithReferences" }, expected.Where(name => !members.Contains(name)).ToHashSet());
        Assert.Equal(expected.Where(members.Contains).Order(StringComparer.Ordinal), matched);
    }

    // Kit's own opens are checked by SW-Agent, so no public member of what a script is given may be on the list.
    [Fact]
    public void No_member_of_Kit_or_the_script_context_is_matched()
    {
        static IEnumerable<Type> WithNested(Type type) => new[] { type }.Concat(type.GetNestedTypes().SelectMany(WithNested));
        var names = typeof(ScriptContext).Assembly.GetExportedTypes().SelectMany(WithNested)
            .SelectMany(type => type.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            .Select(member => member.Name).Distinct(StringComparer.Ordinal);
        Assert.DoesNotContain(names, name => name.All(character => char.IsLetterOrDigit(character) || character == '_') &&
            UncheckedDocumentAccess.Find("x." + name + ";").Length > 0);
    }

    [Theory]
    [InlineData(ReadVerification.Observed, "ctx.SetResult(1);", false, true)]
    [InlineData(ReadVerification.Auto, "ctx.SetResult(1);", false, false)]
    [InlineData(ReadVerification.Auto, "ctx.SetResult(1);", true, true)]
    [InlineData(ReadVerification.Auto, "ctx.SetResult(ctx.Sw.ActiveDoc);", false, true)]
    // A verified request stays verified, and its executor refuses the member.
    [InlineData(ReadVerification.Verified, "ctx.SetResult(ctx.Sw.ActiveDoc);", true, false)]
    public void Auto_observes_a_read_that_names_one(ReadVerification requested, string code, bool targetsNeedIt, bool observed) =>
        Assert.Equal(observed, UncheckedDocumentAccess.Observes(requested, code, () => targetsNeedIt));

    // ctx.Document of a read is the one declared target, never the active document (the stand-in answers no ActiveDoc).
    [Fact]
    public void A_read_s_document_is_its_one_declared_open_target()
    {
        var part = StandIn.Create<ModelDoc2>(("GetPathName", _ => @"C:\m\a.SLDPRT"), ("GetTitle", _ => "a.SLDPRT"));
        var untitled = StandIn.Create<ModelDoc2>(("GetPathName", _ => ""), ("GetTitle", _ => "Part1"));
        var app = StandIn.Create<ISldWorks>(("GetDocuments", _ => new object[] { part, untitled }));
        Assert.Same(part, ObservedReadExecutor.DeclaredDocument(app, [@"C:\m\a.SLDPRT"], CallerContext.Windows));
        Assert.Same(untitled, ObservedReadExecutor.DeclaredDocument(app, ["doc:Part1"], CallerContext.Windows));
        Assert.Null(ObservedReadExecutor.DeclaredDocument(app, [@"C:\m\closed.SLDPRT"], CallerContext.Windows));
        Assert.Null(ObservedReadExecutor.DeclaredDocument(app, [@"C:\m\a.SLDPRT", "doc:Part1"], CallerContext.Windows));
    }

    [Fact]
    public void An_untitled_document_and_a_saved_one_with_the_same_title_are_refused_by_name()
    {
        var saved = StandIn.Create<ModelDoc2>(("GetPathName", _ => @"C:\m\Part1.SLDPRT"), ("GetTitle", _ => "Part1"));
        var untitled = StandIn.Create<ModelDoc2>(("GetPathName", _ => ""), ("GetTitle", _ => "Part1"));
        var longer = StandIn.Create<ModelDoc2>(("GetPathName", _ => ""), ("GetTitle", _ => "Part10"));
        var app = StandIn.Create<ISldWorks>(("GetDocuments", _ => new object[] { saved, longer, untitled }));

        var error = Assert.ThrowsAny<ArgumentException>(() =>
            ObservedReadExecutor.DeclaredDocument(app, ["doc:Part1"], CallerContext.Windows));

        Assert.Contains(@"several open documents: C:\m\Part1.SLDPRT, Part1 (not saved).", error.Message, StringComparison.Ordinal);
        Assert.Same(longer, ObservedReadExecutor.DeclaredDocument(app, ["doc:Part10"], CallerContext.Windows));
    }

    [Fact]
    public void The_refusal_and_the_log_name_the_members_and_never_the_code()
    {
        var found = UncheckedDocumentAccess.Find("var secret = 42; var d = ctx.Sw.ActiveDoc;");
        var refusal = UncheckedDocumentAccess.Refusal(found);
        Assert.Contains("ActiveDoc", refusal, StringComparison.Ordinal);
        Assert.Contains("another window could be active", refusal, StringComparison.Ordinal);
        Assert.Contains("never checked", refusal, StringComparison.Ordinal);
        Assert.Contains("ctx.Document", refusal, StringComparison.Ordinal);
        Assert.Equal("proof.read-unchecked-document: ActiveDoc", UncheckedDocumentAccess.LogLine(found));
    }
}
