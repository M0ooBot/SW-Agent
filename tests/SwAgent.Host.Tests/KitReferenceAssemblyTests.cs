using System.Reflection;
using System.Xml.Linq;
using Basic.Reference.Assemblies;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Xunit;

namespace SwAgent.Host.Tests;

/// <summary>
/// A query compiles against the .NET 10 reference assemblies and Kit's reference assembly, with
/// neither SwAgent.Core nor the SolidWorks interop (SPEC/01 §3, §8.2): what the worker and the
/// published v0 Kit reference assembly rely on.
/// </summary>
public sealed class KitReferenceAssemblyTests
{
    private const string Wrapper = """
        using System;
        using System.Linq;
        using System.Collections.Generic;
        using SwAgent;
        using static SwAgent.Kit;
        using static SwAgent.Kit.Read;

        public static class Query
        {
            public static object Run()
            {
                return (
                    // DESIGN.md §11.1
                    Read.OpenDocuments()
                        .Where(d => d.Type == DocType.Assembly)
                        .Select(d => new { d.Path, Missing = Read.References(d.Path).Where(r => !r.Exists).Select(r => r.Path) })
                        .Where(x => x.Missing.Any())
                        .Concat<object>(FeatureTree("C:\\a.sldprt", "Fillet").Select(f => new { Path = (SwPath?)null, f.Name }))
                        .Concat(OpenDocuments().Select(d => (object)(d.Path is null ? "unsaved" : d.Path.ToString())))
                );
            }
        }
        """;

    [Fact]
    public void Query_compiles_against_kit_reference_assembly_alone()
    {
        var kitRef = KitReferencePath();
        Assert.Contains($"{Path.DirectorySeparatorChar}ref{Path.DirectorySeparatorChar}", kitRef, StringComparison.OrdinalIgnoreCase);

        var compilation = CSharpCompilation.Create(
            "query",
            [CSharpSyntaxTree.ParseText(Wrapper, cancellationToken: TestContext.Current.CancellationToken)],
            [.. Net100.References.All, MetadataReference.CreateFromFile(kitRef)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        using var output = new MemoryStream();
        var result = compilation.Emit(output, cancellationToken: TestContext.Current.CancellationToken);
        var errors = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString()).ToList();
        Assert.Empty(errors);
        Assert.True(result.Success);
    }

    [Fact]
    public void The_reference_assembly_exports_a_batch_for_the_created_document()
    {
        const string code = """
            using SwAgent;

            public static class Snippet
            {
                public static void Run(ScriptContext ctx)
                {
                    using (Kit.Batch(ctx.Document!)) { }
                }
            }
            """;
        var cancel = TestContext.Current.CancellationToken;
        var compilation = CSharpCompilation.Create(
            "snippet",
            [CSharpSyntaxTree.ParseText(code, cancellationToken: cancel)],
            [.. Net100.References.All, MetadataReference.CreateFromFile(KitReferencePath()),
                MetadataReference.CreateFromFile(typeof(ModelDoc2).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        Assert.Empty(compilation.GetDiagnostics(cancel).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        const string member = "M:SwAgent.Kit.Batch(SolidWorks.Interop.sldworks.ModelDoc2)";
        Assert.Single(KitReferenceMembers(), element => (string?)element.Attribute("name") == member);
    }

    [Theory]
    [InlineData(typeof(Kit.Docs), nameof(Kit.Docs.EditClosedPart), "curves-08-rebuild-once")]
    [InlineData(typeof(Kit.Docs), nameof(Kit.Docs.Save), "curves-08-rebuild-once")]
    [InlineData(typeof(Kit.Docs), nameof(Kit.Docs.Export), "files-04-export-a-body-to-step")]
    [InlineData(typeof(Kit.Docs), nameof(Kit.Docs.ImportStepPart), "files-01-batch-convert-step")]
    [InlineData(typeof(Kit.Features), nameof(Kit.Features.SetDrivingDimension), "features-04-read-a-features-dimensions", typeof(ClosedPartEditor))]
    [InlineData(typeof(Kit.Select), nameof(Kit.Select.WithFeature), "reading-04-read-the-selection")]
    public void Kit_members_link_to_the_recipe_that_exercises_their_granted_operation(Type type, string method, string entry,
        Type? firstParameter = null)
    {
        var reflected = type.GetMethods().Single(candidate => candidate.Name == method &&
            (firstParameter is null || candidate.GetParameters().FirstOrDefault()?.ParameterType == firstParameter));
        Assert.Equal(entry, reflected.GetCustomAttribute<EntryAttribute>()?.Id);
        var member = "M:" + type.FullName!.Replace('+', '.') + "." + method + "(" +
            (firstParameter is null ? "" : firstParameter.FullName + ",");
        Assert.Equal(entry, LinkedEntry(KitReferenceMembers().Single(element =>
            ((string?)element.Attribute("name"))?.StartsWith(member, StringComparison.Ordinal) == true)));
    }

    [Fact]
    public void The_import_member_names_its_exact_packaged_script_and_scope_entry()
    {
        const string prefix = "M:SwAgent.Kit.Docs.ImportStepPart(";
        var member = KitReferenceMembers().Single(element =>
            ((string?)element.Attribute("name"))?.StartsWith(prefix, StringComparison.Ordinal) == true);
        var script = member.Element("packaged-script");
        Assert.Equal("convert-step-part", (string?)script?.Attribute("id"));
        Assert.Equal("files-06-import-standalone-step-part", (string?)script?.Attribute("entry"));
    }

    [Fact]
    public void Only_the_integer_preference_overload_links_to_the_step_protocol_recipe()
    {
        const string entry = "files-04-export-a-body-to-step";
        var overloads = typeof(Kit.Prefs).GetMethods().Where(method => method.Name == nameof(Kit.Prefs.With));
        var linked = Assert.Single(overloads, method => method.GetCustomAttribute<EntryAttribute>() is not null);
        Assert.Equal(typeof(swUserPreferenceIntegerValue_e), linked.GetParameters()[0].ParameterType);
        Assert.Equal(entry, linked.GetCustomAttribute<EntryAttribute>()!.Id);

        const string prefix = "M:SwAgent.Kit.Prefs.With(";
        var documented = Assert.Single(KitReferenceMembers().Where(element =>
            ((string?)element.Attribute("name"))?.StartsWith(prefix, StringComparison.Ordinal) == true),
            element => LinkedEntry(element) is not null);
        Assert.StartsWith(prefix + "SolidWorks.Interop.swconst.swUserPreferenceIntegerValue_e,", (string?)documented.Attribute("name"), StringComparison.Ordinal);
        Assert.Equal(entry, LinkedEntry(documented));
    }

    private static IEnumerable<XElement> KitReferenceMembers()
    {
        using var input = File.OpenRead(Path.ChangeExtension(typeof(Kit).Assembly.Location, ".xml"));
        return XDocument.Load(input).Descendants("member");
    }

    private static string KitReferencePath() => typeof(KitReferenceAssemblyTests).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "KitReferenceAssembly").Value!;

    private static string? LinkedEntry(XElement member) => (string?)member.Element("entry")?.Attribute("id");
}
