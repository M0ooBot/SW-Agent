using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>SPEC/11 §4.1 on SolidWorks 2024: the worker's compiled code is scanned for calls that can open a document.</summary>
public sealed class ExtensionOpenScanTests
{
    [Fact]
    public void A_package_that_calls_an_open_member_is_named_and_one_that_does_not_is_not()
    {
        var host = Path.GetDirectoryName(typeof(ExtensionOpenScan).Assembly.Location)!;

        var found = ExtensionOpenScan.Find(host, [Path.GetFileName(typeof(ExtensionOpenScan).Assembly.Location)]);
        var clean = ExtensionOpenScan.Find(host, ["SwAgent.Win32.dll"]);

        Assert.Contains("OpenDoc6", found);
        Assert.DoesNotContain("ActiveDoc", found);
        Assert.Empty(clean);
    }

    // A plan's operation named like a member is data; the same literal in code that can call by name is a call.
    [Theory]
    [InlineData("public static string Run() => \"NewPart\";", false)]
    [InlineData("public static object? Run(object app) => app.GetType().InvokeMember(\"NewPart\", System.Reflection.BindingFlags.InvokeMethod, null, app, null);", true)]
    [InlineData("public static object? Run(object app) => app.GetType().GetMethod(\"OpenDoc6\");", true)]
    public void A_literal_name_counts_only_where_code_can_call_by_name(string member, bool counted)
    {
        var folder = Directory.CreateTempSubdirectory("swagent-scan-").FullName;
        try
        {
            var compilation = CSharpCompilation.Create("scanned",
                [CSharpSyntaxTree.ParseText("#nullable enable\npublic static class Scanned { " + member + " }", cancellationToken: TestContext.Current.CancellationToken)],
                [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            var result = compilation.Emit(Path.Combine(folder, "scanned.dll"), cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(result.Success, string.Join("; ", result.Diagnostics));

            Assert.Equal(counted, ExtensionOpenScan.Find(folder, ["scanned.dll"]).Length != 0);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Theory]
    [InlineData("OpenDoc6", true)]
    [InlineData("IOpenDoc6", true)]
    [InlineData("NewDocument", true)]
    [InlineData("RunCommand", true)]
    [InlineData("ActiveDoc", false)]
    [InlineData("ActivateDoc3", false)]
    [InlineData("Activate", false)]
    [InlineData("GetOpenDocumentByName", false)]
    public void Only_members_that_can_open_count(string name, bool opens) => Assert.Equal(opens, UncheckedDocumentAccess.CanOpen(name));
}
