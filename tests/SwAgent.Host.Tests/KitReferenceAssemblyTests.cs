using System.Reflection;
using Basic.Reference.Assemblies;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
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
        var kitRef = typeof(KitReferenceAssemblyTests).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "KitReferenceAssembly").Value!;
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
}
