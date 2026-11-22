using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class StepPartInputTests
{
    [Theory]
    [InlineData("AUTOMOTIVE_DESIGN")]
    [InlineData("AUTOMOTIVE_DESIGN { 1 0 10303 214 1 1 1 1 }")]
    public void Classifier_accepts_AP214_and_ignores_entity_names_in_comments_and_strings(string schema) =>
        WithExchange(schema, "", path => StepPartInput.RequireStandalone(path, TestContext.Current.CancellationToken));

    [Theory]
    [InlineData("#7 = NEXT_ASSEMBLY_USAGE_OCCURRENCE('a',#2,#2);", "assembly relationships")]
    [InlineData("#7 = DOCUMENT_FILE('file',#1);", "external references")]
    [InlineData("#7 = PRODUCT('second part');", "exactly one PRODUCT")]
    [InlineData("#7 = SPHERICAL_SURFACE(#1,1.);", "SPHERICAL_SURFACE")]
    [InlineData("#7 = product('unknown syntax');", "uppercase ASCII")]
    public void Classifier_refuses_unsupported_or_ambiguous_structure(string fragment, string reason) =>
        WithExchange("AUTOMOTIVE_DESIGN", fragment, path =>
            Assert.Contains(reason, Assert.Throws<IOException>(() => StepPartInput.RequireStandalone(path,
                TestContext.Current.CancellationToken)).Message, StringComparison.Ordinal));

    private static void WithExchange(string schema, string fragment, Action<string> check)
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, $$"""
                ISO-10303-21;
                HEADER;
                FILE_DESCRIPTION (('test'), '2;1');
                FILE_NAME('test');
                FILE_SCHEMA(('{{schema}}'));
                ENDSEC;
                DATA;
                /* NEXT_ASSEMBLY_USAGE_OCCURRENCE('test') */
                #1 = PRODUCT('Name with ''quoted'' DOCUMENT_FILE( text');
                #2 = PRODUCT_DEFINITION(#1);
                #3 = MANIFOLD_SOLID_BREP(#4);
                #4 = CLOSED_SHELL(#5);
                #5 = ADVANCED_BREP_SHAPE_REPRESENTATION(#3);
                {{fragment}}
                ENDSEC;
                END-ISO-10303-21;
                """);
            check(file);
        }
        finally
        {
            File.Delete(file);
        }
    }
}
