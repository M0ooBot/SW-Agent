using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class FirstSaveDestinationTests
{
    private static readonly string SavedFolder = Directory.CreateTempSubdirectory("SwAgentSaved").FullName;

    private static string Saved(string leaf)
    {
        var path = Path.Combine(SavedFolder, leaf);
        File.WriteAllText(path, "");
        return path;
    }

    public interface IAssemblyModel : ModelDoc2, AssemblyDoc;

    public interface IDrawingModel : ModelDoc2, DrawingDoc;

    public interface IPartModel : ModelDoc2, PartDoc;

    private const string Destination = @"C:\work\new\bracket.sldprt";
    private static readonly ModelDoc2 Source = Model("Part7", "");

    [Fact]
    public void An_open_assembly_that_only_holds_other_saved_files_does_not_hold_the_new_part()
    {
        Require(Assembly("", Component(Saved("other.sldprt"), model: null), Component(@"C:\work\loaded.sldprt", Model("loaded", @"C:\work\loaded.sldprt"))));
    }

    [Theory]
    [InlineData("", false, "without a complete file path")]
    [InlineData("Part7", false, "without a complete file path")]
    [InlineData(@"C:\work\stale.sldprt", true, "holds it as the component")]
    public void A_component_that_is_or_may_be_the_unsaved_part_refuses(string path, bool loaded, string expected)
    {
        var refusal = Assert.Throws<IOException>(() => Require(Assembly("", Component(path, loaded ? Source : null))));

        Assert.Contains(expected, refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_save_sets_own_assembly_may_hold_its_unsaved_parts()
    {
        var own = Assembly("", Component("", Source));

        Require(own, ownAssembly: own);
    }

    [Fact]
    public void The_file_name_in_another_folder_refuses_as_a_component_and_as_a_document()
    {
        foreach (var holder in new[]
        {
            Assembly("", Component(@"C:\work\old\Bracket.SLDPRT", model: null)),
            Model("Bracket", @"C:\work\old\bracket.sldprt"),
        })
        {
            var refusal = Assert.Throws<IOException>(() => Require(holder));
            Assert.Equal(SafetyRules.FloorSameNameDocument, SafetyRules.RuleOf(refusal));
        }
    }

    [Theory]
    [InlineData("Part7", "")]
    [InlineData("Base", "")]
    [InlineData("Base", "Base")]
    [InlineData("Base", @"C:\nowhere-at-all\Base.sldprt")]
    public void A_reference_without_a_complete_path_to_an_existing_file_refuses(string name, string path)
    {
        var refusal = Assert.Throws<IOException>(() => Require(Model("derived", "", name, path)));

        Assert.Contains("without a complete path to an existing file", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_saved_reference_refuses_only_for_the_new_file_name()
    {
        var folder = Directory.CreateTempSubdirectory("SwAgentFirstSave");
        try
        {
            var other = Path.Combine(folder.FullName, "base.sldprt");
            var named = Path.Combine(folder.FullName, "bracket.sldprt");
            File.WriteAllText(other, "");
            File.WriteAllText(named, "");

            Require(Model("derived", "", "base", other));
            var refusal = Assert.Throws<IOException>(() => Require(Model("derived", "", "bracket", named)));

            Assert.Equal(SafetyRules.FloorSameNameDocument, SafetyRules.RuleOf(refusal));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void A_holder_that_already_names_the_destination_refuses()
    {
        var refusal = Assert.Throws<IOException>(() => Require(Assembly("", Component(Destination, model: null))));

        Assert.Equal(SafetyRules.FloorSameNameDocument, SafetyRules.RuleOf(refusal));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    public void An_unclear_comparison_refuses(int answer)
    {
        var refusal = Assert.Throws<IOException>(() => Require(Model("other", ""), same: (_, _) => answer));

        Assert.Contains("could not compare", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_unsaved_document_must_be_listed_exactly_once()
    {
        var refusal = Assert.Throws<IOException>(() => Require(Model("other", ""), same: (_, _) => 0));

        Assert.Contains("exactly once", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_a_holder_with_an_unloaded_sub_assembly_is_named_as_unread()
    {
        Assert.Empty(Require(Assembly(@"C:\work\flat.sldasm", Component(Saved("part.sldprt"), model: null))));
        Assert.Equal([@"C:\work\top.sldasm"],
            Require(Assembly(@"C:\work\top.sldasm", Component(Saved("sub.sldasm"), model: null))));
    }

    [Fact]
    public void Drawing_views_refuse_for_the_unsaved_part_and_not_for_an_empty_view()
    {
        Require(Drawing("", model: null));
        Require(Drawing(@"C:\work\other.sldprt", Model("other", @"C:\work\other.sldprt")));
        Assert.Equal(["Sheet"], Require(Drawing(Saved("sub.sldasm"), model: null)));

        Assert.Throws<IOException>(() => Require(Drawing("", Source)));
        Assert.Throws<IOException>(() => Require(Drawing("Part7", model: null)));
        var named = Assert.Throws<IOException>(() => Require(Drawing(@"C:\elsewhere\bracket.sldprt", model: null)));
        Assert.Equal(SafetyRules.FloorSameNameDocument, SafetyRules.RuleOf(named));
    }

    [Fact]
    public void A_file_that_appears_after_preflight_is_checked_as_an_existing_one()
    {
        var folder = Directory.CreateTempSubdirectory("SwAgentFirstSave");
        try
        {
            var destination = WritePreflight.Resolve(Path.Combine(folder.FullName, "bracket.sldprt"));
            var assembly = Path.Combine(folder.FullName, "holder.sldasm");
            var ownership = Ownership([new(assembly, "holder", true)], unloaded: [], problems: []);
            object[] documents = [Source];
            var app = App(documents);

            Assert.True(WritePreflight.RequireFirstSaveDestination(destination, () => ownership, app, 1, new(Source),
                CancellationToken.None).Vacant);
            File.WriteAllText(destination, "appeared");
            var refusal = Assert.Throws<IOException>(() => WritePreflight.RequireFirstSaveDestination(destination, () => ownership,
                app, 1, new(Source), CancellationToken.None));

            Assert.Contains("save under a new file name", refusal.Message, StringComparison.Ordinal);
        }
        finally { folder.Delete(recursive: true); }
    }

    // The ownership check passes with only parts open: a broken reference and another file of the name refused nothing before.
    [Fact]
    public void Where_the_ownership_check_passes_a_first_save_is_not_refused_and_the_name_is_noted()
    {
        var leaf = "bracket-" + Guid.NewGuid().ToString("N") + ".sldprt";
        var destination = WritePreflight.Resolve(Path.Combine(Path.GetTempPath(), leaf));
        var twin = @"C:\elsewhere\" + leaf;
        var ownership = Ownership([new(twin, "bracket", true)], unloaded: [], problems: []);
        object[] documents = [Source, Model("bracket", twin), Model("broken", "", "base", "")];

        var result = WritePreflight.RequireFirstSaveDestination(destination, () => ownership, App(documents), 1, new(Source),
            CancellationToken.None);

        Assert.True(result.Vacant);
        Assert.Empty(result.Unread);
        Assert.Contains(twin, Assert.Single(result.Notes), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("broken")]
    [InlineData("twin")]
    public void Where_the_ownership_check_refuses_the_proof_in_its_place_is_strict(string other)
    {
        var leaf = "bracket-" + Guid.NewGuid().ToString("N") + ".sldprt";
        var destination = WritePreflight.Resolve(Path.Combine(Path.GetTempPath(), leaf));
        var ownership = Ownership([new(@"C:\elsewhere\holder.sldasm", "holder", true)], unloaded: [], problems: []);
        object[] documents = [Source, other == "twin"
            ? Model("bracket", @"C:\elsewhere\" + leaf)
            : Model("broken", "", "base", "")];

        var refusal = Assert.Throws<IOException>(() => WritePreflight.RequireFirstSaveDestination(destination, () => ownership,
            App(documents), 1, new(Source), CancellationToken.None));

        Assert.Contains(other == "twin" ? "already the file name" : "without a complete path", refusal.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Destination_advice_is_shown_and_does_not_bind_the_plan()
    {
        var result = new FirstSaveDestinationResult(true, [@"C:\work\top.sldasm"], ["A note."]);
        Assert.Equal(2, result.Advice().Length);
        var request = new AgentWriteRequest(new InstanceRef(1, DateTimeOffset.UnixEpoch), "code", "writes-new-files", [], null,
            new JsonObject(), null, null, "agent-managed", "purpose", "generation");
        AgentWritePlan Plan(params (string Key, string Value)[] rows)
        {
            var evidence = new JsonObject();
            foreach (var (key, value) in rows)
                evidence[key] = key == AgentWritePlan.DestinationAdviceEvidence ? new JsonArray(value) : JsonValue.Create(value);
            return new(request, AgentWritePlan.FirstSave, "34.1.1", true, "manual-checked-copy", null, null, null, evidence);
        }

        var bare = Plan(("outputTree", "same"));
        var advised = Plan(("outputTree", "same"), (AgentWritePlan.DestinationAdviceEvidence, "A note."));

        Assert.True(advised.BindsAs(bare));
        Assert.False(advised.BindsAs(Plan(("outputTree", "other"))));
        Assert.Equal(" A note.", advised.DestinationAdvice());
        Assert.Equal("", bare.DestinationAdvice());
    }

    [Fact]
    public void A_part_that_counts_references_and_lists_none_refuses()
    {
        var extension = StandIn.Create<ModelDocExtension>(("GetDependencies", _ => null), ("ListExternalFileReferencesCount", _ => 2));
        var mirrored = StandIn.Create<IPartModel>(("GetTitle", _ => "Mirrored"), ("GetPathName", _ => ""),
            ("get_Extension", _ => extension));

        var refusal = Assert.Throws<IOException>(() => Require(mirrored));

        Assert.Contains("does not list", refusal.Message, StringComparison.Ordinal);
    }

    // An unsaved part has no file: a component or view that is not loaded and has none may be it, whatever path is reported.
    [Fact]
    public void An_unloaded_component_or_view_without_a_file_refuses()
    {
        const string missing = @"C:\nowhere-at-all\Part3.sldprt";

        var component = Assert.Throws<IOException>(() => Require(Assembly("", Component(missing, model: null))));
        var view = Assert.Throws<IOException>(() => Require(Drawing(missing, model: null)));

        Assert.Contains("has no file at", component.Message, StringComparison.Ordinal);
        Assert.Contains("in a view", view.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_missing_component_refuses()
    {
        var holder = StandIn.Create<IAssemblyModel>(("GetTitle", _ => "Holder"), ("GetPathName", _ => ""),
            ("GetComponents", _ => Array.Empty<object>()), ("GetComponentCount", _ => 1));

        Assert.Throws<IOException>(() => Require(holder));
    }

    [Fact]
    public void A_new_file_lists_unread_assemblies_and_an_existing_one_still_refuses_for_them()
    {
        var folder = Path.GetTempPath();
        var destination = Path.Combine(folder, "vacant-" + Guid.NewGuid().ToString("N") + ".sldprt");
        var assembly = Path.Combine(folder, "holder-" + Guid.NewGuid().ToString("N") + ".sldasm");
        var ownership = Ownership([new(assembly, "holder", true), new("", "Untitled assembly", true), new("", "Part7", true)],
            unloaded: [], problems: []);
        var unread = new List<string>();

        var refused = WritePreflight.InspectOwnership(ownership, Set(destination), [], output: null, CancellationToken.None,
            attachedPid: 1, unread: unread, firstSaveTitle: "Part7");
        var strict = WritePreflight.InspectOwnership(ownership, Set(destination), [], output: null, CancellationToken.None,
            attachedPid: 1);

        // The unsaved part itself is standalone or it refuses, as before.
        Assert.Contains("'Part7'", Assert.Single(refused), StringComparison.Ordinal);
        Assert.Equal(2, unread.Count);
        Assert.Equal(3, strict.Count);
    }

    [Fact]
    public void A_listed_component_of_the_new_path_and_an_uninspected_process_still_refuse()
    {
        var destination = Path.Combine(Path.GetTempPath(), "vacant-" + Guid.NewGuid().ToString("N") + ".sldprt");
        var listed = Ownership([], unloaded: [new(destination, "holder", "suppressed")], problems: []);
        var other = Ownership([], unloaded: [], problems: ["SolidWorks PID 2: not inspected."]);

        Assert.Throws<IOException>(() => WritePreflight.InspectOwnership(listed, Set(destination), [], output: null,
            CancellationToken.None, unread: []));
        Assert.Single(WritePreflight.InspectOwnership(other, Set(destination), [], output: null, CancellationToken.None,
            unread: []));
    }

    private static HashSet<string> Set(string path) => new(PathIdentity.Comparer) { WritePreflight.Resolve(path) };

    private static WriteOwnership Ownership(OpenDocument[] documents, WriteOwnership.UnloadedReference[] unloaded,
        string[] problems) =>
        new([new(1, DateTimeOffset.UnixEpoch, documents, [], [], unloaded)], problems, [.. problems.Select(_ => 2)]);

    private static ISldWorks App(object[] documents, Func<object?, object?, int>? same = null) =>
        StandIn.Create<ISldWorks>(("GetDocuments", _ => documents), ("GetDocumentCount", _ => documents.Length),
            ("IsSame", args => same?.Invoke(args[0], args[1]) ?? (ReferenceEquals(args[0], args[1]) ? 1 : 0)));

    private static string[] Require(ModelDoc2 holder, ModelDoc2? ownAssembly = null, Func<object?, object?, int>? same = null) =>
        FirstSaveDestination.RequireUnheld(App([Source, holder], same), new(Source, ownAssembly), Destination, CancellationToken.None);

    private static IDrawingModel Drawing(string name, ModelDoc2? model)
    {
        var sheet = StandIn.Create<View>();
        var view = StandIn.Create<View>(("GetReferencedModelName", _ => name), ("get_ReferencedDocument", _ => model));
        object[] sheets = [new object[] { sheet, view }];
        var extension = Extension(null, "");
        return StandIn.Create<IDrawingModel>(("GetTitle", _ => "Sheet"), ("GetPathName", _ => ""),
            ("get_Extension", _ => extension), ("GetViews", _ => sheets), ("GetSheetCount", _ => 1));
    }

    private static ModelDoc2 Model(string title, string path, string? reference = null, string referencePath = "")
    {
        var extension = Extension(reference, referencePath);
        return StandIn.Create<ModelDoc2>(("GetTitle", _ => title), ("GetPathName", _ => path), ("get_Extension", _ => extension));
    }

    private static IAssemblyModel Assembly(string path, params Component2[] components)
    {
        var extension = Extension(null, "");
        object[] listed = [.. components];
        return StandIn.Create<IAssemblyModel>(("GetTitle", _ => "Holder"), ("GetPathName", _ => path),
            ("get_Extension", _ => extension), ("GetComponents", _ => listed), ("GetComponentCount", _ => listed.Length));
    }

    private static ModelDocExtension Extension(string? reference, string path) =>
        StandIn.Create<ModelDocExtension>(("GetDependencies", _ => reference is null ? null : new[] { reference, path }));

    private static Component2 Component(string path, ModelDoc2? model) =>
        StandIn.Create<Component2>(("get_Name2", _ => "Component-1"), ("GetPathName", _ => path), ("GetModelDoc2", _ => model));
}
