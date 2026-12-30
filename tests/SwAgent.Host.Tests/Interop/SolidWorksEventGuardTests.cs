using System.Collections.Immutable;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using SolidWorks.Interop.sldworks;
using Xunit;

namespace SwAgent.Host.Tests.Interop;

/// <summary>
/// The guards that keep product code off the interop's <c>_Event</c> interfaces (#51): a type test or cast on one is a
/// FindConnectionPoint that crashes SolidWorks for an interface the document does not raise, and each += on one is one
/// more Advise. The banned-symbol analyzer the product builds with catches += and typeof; the source scan catches casts
/// and patterns, which the analyzer does not see.
/// </summary>
public sealed partial class SolidWorksEventGuardTests
{
    [Theory]
    [InlineData("PartDoc part = (PartDoc)model; part.ModifyNotify += () => 0;")]
    [InlineData("((DPartDocEvents_Event)model).ModifyNotify += () => 0;")]
    [InlineData("SldWorks app = null!; app.FileOpenPostNotify += _ => 0;")]
    [InlineData("AssemblyDoc assembly = (AssemblyDoc)model; assembly.ComponentConfigurationChangeNotify -= (_, _, _) => 0;")]
    [InlineData("var type = typeof(DDrawingDocEvents_Event);")]
    public void The_banned_symbol_analyzer_catches_subscriptions_through_event_and_coclass_types(string statement)
    {
        Assert.Contains("RS0030", Analyze(statement));
    }

    [Theory]
    [InlineData("var kind = model is IAssemblyDoc ? 2 : model is IPartDoc ? 1 : 0;")]
    [InlineData("var events = typeof(DPartDocEvents);")]
    public void The_banned_symbol_analyzer_lets_document_interfaces_through(string statement)
    {
        Assert.DoesNotContain("RS0030", Analyze(statement));
    }

    [Fact]
    public void Product_code_never_names_an_interop_event_interface_or_subscribes_with_plus_equals()
    {
        var root = RepoRoot();
        var offending = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .SelectMany(path => EventInterfaceUses(File.ReadAllText(path)).Select(use => $"{Path.GetRelativePath(root, path)}:{use}"))
            .ToArray();
        Assert.Empty(offending);
    }

    [Theory]
    [InlineData("var part = model is DPartDocEvents_Event;")]
    [InlineData("var part = model as DAssemblyDocEvents_Event;")]
    [InlineData("var part = (DDrawingDocEvents_Event)model;")]
    [InlineData("switch (model) { case DPartDocEvents_Event events: break; }")]
    [InlineData("var found = model is SolidWorks.Interop.sldworks.DSldWorksEvents_Event { } app;")]
    [InlineData("part.ModifyNotify += handler;")]
    [InlineData("app.ActiveDocChangeNotify -= handler;")]
    public void The_source_scan_finds_event_interfaces_and_plus_equals_subscriptions(string statement)
    {
        Assert.NotEmpty(EventInterfaceUses(Wrap(statement)));
    }

    [Theory]
    [InlineData("// var part = model is DPartDocEvents_Event;")]
    [InlineData("/* var part = (DPartDocEvents_Event)model; */")]
    [InlineData("/// <c>DPartDocEvents_Event</c>")]
    [InlineData("var text = \"DPartDocEvents_Event\";")]
    [InlineData("var events = typeof(DPartDocEvents);")]
    [InlineData("var part = model is IPartDoc;")]
    [InlineData("connection.Notify += notify;")]
    [InlineData("count += 1;")]
    public void The_source_scan_ignores_comments_strings_and_document_interfaces(string statement)
    {
        Assert.Empty(EventInterfaceUses(Wrap(statement)));
    }

    /// <summary>Identifiers naming an <c>*Events_Event</c> interface, and += or -= on a member named <c>…Notify</c>, in
    /// code only: comments and strings are trivia or literals, never identifier tokens.</summary>
    internal static IEnumerable<string> EventInterfaceUses(string code)
    {
        var root = CSharpSyntaxTree.ParseText(code).GetRoot();
        foreach (var token in root.DescendantTokens())
        {
            if (token.IsKind(SyntaxKind.IdentifierToken) && EventInterfaceName().IsMatch(token.ValueText))
                yield return $"{token.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: {token.ValueText}";
        }
        foreach (var assignment in root.DescendantNodes().OfType<AssignmentExpressionSyntax>())
        {
            if (assignment.Kind() is not (SyntaxKind.AddAssignmentExpression or SyntaxKind.SubtractAssignmentExpression))
                continue;
            var name = assignment.Left switch
            {
                MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
                IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
                _ => "",
            };
            if (EventName().IsMatch(name))
                yield return $"{assignment.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: {assignment.OperatorToken.ValueText} on {name}";
        }
    }

    [GeneratedRegex(@"^D\w+Events_Event$")]
    private static partial Regex EventInterfaceName();

    // SolidWorks events end in Notify, optionally numbered (DestroyNotify2); a bare "Notify" is someone else's event.
    [GeneratedRegex(@"^\w+Notify\d*$")]
    private static partial Regex EventName();

    private static string Wrap(string statement) =>
        "class C { void M(object model, dynamic part, dynamic app, dynamic connection, System.Func<int> handler, int count, System.Action notify) {\n" +
        statement + "\n} }";

    /// <summary>The RS diagnostics the product's banned-symbol analyzer and src/BannedSymbols.txt report for a statement
    /// in a method with a <c>ModelDoc2 model</c> in scope.</summary>
    private static ImmutableArray<string> Analyze(string statement)
    {
        var code = "using SolidWorks.Interop.sldworks;\nstatic class C { static void M(ModelDoc2 model) {\n" + statement + "\n} }";
        var compilation = CSharpCompilation.Create("Banned", [CSharpSyntaxTree.ParseText(code)],
            [.. Basic.Reference.Assemblies.Net100.References.All, MetadataReference.CreateFromFile(typeof(ModelDoc2).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        Assert.Empty(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var banned = new FileText(Path.Combine(RepoRoot(), "src", "BannedSymbols.txt"));
        var diagnostics = compilation.WithAnalyzers(BannedApiAnalyzers.Value, new AnalyzerOptions([banned]))
            .GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken).GetAwaiter().GetResult();
        return [.. diagnostics.Select(diagnostic => diagnostic.Id)];
    }

    private static readonly Lazy<ImmutableArray<DiagnosticAnalyzer>> BannedApiAnalyzers = new(() =>
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "BannedApiAnalyzers");
        ImmutableArray<DiagnosticAnalyzer> analyzers =
        [
            .. Directory.EnumerateFiles(folder, "*.dll")
                .Select(Assembly.LoadFrom)
                .SelectMany(assembly => assembly.GetTypes())
                .Where(type => !type.IsAbstract && typeof(DiagnosticAnalyzer).IsAssignableFrom(type)
                    && type.GetCustomAttributes<DiagnosticAnalyzerAttribute>().Any(attribute => attribute.Languages.Contains(LanguageNames.CSharp)))
                .Select(type => (DiagnosticAnalyzer)Activator.CreateInstance(type)!),
        ];
        Assert.NotEmpty(analyzers);
        return analyzers;
    });

    // On SolidWorks 2024 an advised application event sink can crash SolidWorks when documents are closed (spike 14), so
    // nothing of the unrestricted write names one.
    [Fact]
    public void The_unrestricted_write_subscribes_to_no_application_event()
    {
        var files = Directory.GetFiles(Path.Combine(RepoRoot(), "src", "SwAgent.Host", "Jobs"), "*Unrestricted*.cs");
        Assert.Contains(files, path => path.EndsWith("UnrestrictedEvents.cs", StringComparison.Ordinal));
        Assert.DoesNotContain(files, path =>
        {
            var source = File.ReadAllText(path);
            return source.Contains("DSldWorksEvents", StringComparison.Ordinal) || source.Contains("ReadSessionNotices", StringComparison.Ordinal);
        });
    }

    // These owners read their documents' own notices and nothing of the application, so they advise nothing on it (spike 14).
    [Theory]
    [InlineData("LivePartReleaseWitness")]
    [InlineData("QualifiedCreatedDocumentObservation")]
    [InlineData("LivePartWriteAct")]
    [InlineData("OpenConfigurationSplitSource")]
    [InlineData("CleanDocuments")]
    public void An_owner_of_document_notices_only_asks_for_no_application_events(string name)
    {
        var created = File.ReadAllLines(Path.Combine(RepoRoot(), "src", "SwAgent.Host", "Jobs", name + ".cs"))
            .Where(line => line.Contains("new ReadSessionNotices(", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(created);
        Assert.All(created, line => Assert.Contains("applicationEvents: false", line, StringComparison.Ordinal));
    }

    // Every file that may name the application's event interface. A new one is a new application subscription, which on
    // SolidWorks 2024 can crash SolidWorks when documents are closed (spike 14).
    [Fact]
    public void Only_the_listed_files_name_the_application_event_interface()
    {
        var root = Path.Combine(RepoRoot(), "src");
        var named = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .Where(path => Regex.IsMatch(File.ReadAllText(path), @"\bDSldWorksEvents\b"))
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Order(StringComparer.Ordinal);

        Assert.Equal(
            [
                "SwAgent.Host/Documents/HiddenOpenPresentation.cs",
                "SwAgent.Host/Documents/PartUiObservation.cs",
                // Names it to refuse it where it can crash SolidWorks.
                "SwAgent.Host/Interop/SolidWorksEvents.cs",
                "SwAgent.Host/Verification/ReadSessionNotices.cs",
            ], named);
    }

    private static string RepoRoot()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "src")))
            root = root.Parent;
        Assert.NotNull(root);
        return root.FullName;
    }

    private sealed class FileText(string path) : AdditionalText
    {
        public override string Path { get; } = path;
        public override SourceText GetText(CancellationToken cancellationToken = default) => SourceText.From(File.ReadAllText(Path));
    }
}
