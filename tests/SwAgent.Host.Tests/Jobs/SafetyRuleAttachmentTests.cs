using System.Diagnostics;
using SwAgent.Core.Errors;
using SwAgent.Core.Safety;
using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using SwAgent.Win32.Files;
using SwHiddenOpen;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>SPEC/11 §2.2: refusals carry their rule from the real throw sites, keeping their exception types.</summary>
public sealed class SafetyRuleAttachmentTests
{
    [Fact]
    public void An_output_root_that_is_not_a_directory_is_the_declared_folder_contract()
    {
        var folder = Directory.CreateTempSubdirectory("SwAgentRuleScope");
        try
        {
            var file = Path.Combine(folder.FullName, "not-a-folder.txt");
            File.WriteAllText(file, "x");
            var refusal = Assert.Throws<IOException>(() => WritePreflight.Inventory(file, new HashSet<FileObjectIdentity>(), TestContext.Current.CancellationToken));
            Assert.Equal(SafetyRules.ContractOutputFolder, SafetyRules.RuleOf(refusal));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void A_physical_alias_in_the_output_is_path_identity_and_a_junction_is_a_reparse_point()
    {
        var folder = Directory.CreateTempSubdirectory("SwAgentRuleScope");
        var link = Path.Combine(folder.FullName, "junction");
        try
        {
            var step = Path.Combine(folder.FullName, "existing.step");
            File.WriteAllText(step, "original contents");
            var token = TestContext.Current.CancellationToken;
            var alias = Assert.Throws<IOException>(() => WritePreflight.Inventory(folder.FullName,
                new HashSet<FileObjectIdentity> { FileObjectIdentity.Read(step) }, token));
            Assert.Equal(SafetyRules.FloorPathIdentity, SafetyRules.RuleOf(alias));

            var target = Directory.CreateTempSubdirectory("SwAgentRuleTarget");
            try
            {
                Junction(link, target.FullName);
                var reparse = Assert.Throws<IOException>(() => WritePreflight.Inventory(folder.FullName, new HashSet<FileObjectIdentity>(), token));
                Assert.Equal(SafetyRules.ProofPathReparse, SafetyRules.RuleOf(reparse));
                var root = Assert.Throws<IOException>(() => WritePreflight.Inventory(link, new HashSet<FileObjectIdentity>(), token));
                Assert.Equal(SafetyRules.ProofPathReparse, SafetyRules.RuleOf(root));
                // A junction is a reparse point, not the identity floor (SPEC/11 §3). An output tree and a declared path resolved
                // outside the live save route have no relaxed path, and say so.
                var declared = Assert.Throws<IOException>(() => WritePreflight.ResolveDeclaredPath(link, "Output folder"));
                Assert.Equal(SafetyRules.ProofPathReparse, SafetyRules.RuleOf(declared));
                Assert.True(SafetyRules.HasNoRelaxedPath(declared));
                Assert.True(SafetyRules.HasNoRelaxedPath(reparse));
                Assert.True(SafetyRules.HasNoRelaxedPath(root));
            }
            finally
            {
                if (Directory.Exists(link))
                    Directory.Delete(link);
                target.Delete(recursive: true);
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void Document_write_refusals_name_the_floor_rules()
    {
        DocumentWritePreflight.Target Target(DocumentWritePreflight.State state) => new(@"C:\models\part.sldprt", state, "detail");

        var foreign = DocumentWritePreflight.Refuse("modifies-models", [Target(DocumentWritePreflight.State.Foreign)])!;
        Assert.Equal(SafetyRules.FloorForeignInstance, foreign.RuleId);
        Assert.Equal(SafetyRules.FloorForeignInstance,
            DocumentWritePreflight.Refuse("modifies-models", [Target(DocumentWritePreflight.State.ForeignUnloaded)])!.RuleId);
        Assert.Equal(SafetyRules.FloorForeignHiddenDocument,
            DocumentWritePreflight.Refuse("edits-open-document", [Target(DocumentWritePreflight.State.Hidden)])!.RuleId);
        Assert.Equal(SafetyRules.FloorSaveWritesBystanders, DocumentWritePreflight.Refuse("modifies-models",
            [Target(DocumentWritePreflight.State.Visible)], dirtyAssemblyComponents: () => "Assembly save refused.")!.RuleId);
        // A route the legacy profile lacks is not a safety rule.
        Assert.Null(DocumentWritePreflight.Refuse("edits-open-document", [Target(DocumentWritePreflight.State.Visible)])!.RuleId);
        Assert.Null(DocumentWritePreflight.Refuse("modifies-models", [Target(DocumentWritePreflight.State.Loaded)], closedTargetsOnly: true)!.RuleId);

        // The string form the existing callers read is unchanged, and the exception form carries the rule.
        Assert.Equal(foreign.Message, DocumentWritePreflight.Refusal("modifies-models", [Target(DocumentWritePreflight.State.Foreign)]));
        var thrown = foreign.ToException();
        Assert.IsType<IOException>(thrown);
        Assert.Equal(SafetyRules.FloorForeignInstance, SafetyRules.RuleOf(thrown));
    }

    [Fact]
    public void A_refusal_decides_the_rule_of_its_own_code_but_not_of_a_lost_or_cancelled_call()
    {
        var conflict = SafetyRules.Attach(new DocumentNameConflictException(@"C:\models\part.sldprt", @"D:\other\part.sldprt", false),
            SafetyRules.FloorSameNameDocument);
        var refused = JobErrors.Classify(conflict, cancelRequested: false, connectionLost: false);
        Assert.Equal((ErrorCode.InvalidArgument, SafetyRules.FloorSameNameDocument), (refused.Code, refused.RuleId));

        var lost = JobErrors.Classify(conflict, cancelRequested: false, connectionLost: true);
        Assert.Equal((ErrorCode.SwLost, (string?)null), (lost.Code, lost.RuleId));
        var cancelled = JobErrors.Classify(SafetyRules.Attach(new OperationCanceledException(), SafetyRules.FloorPathIdentity),
            cancelRequested: true, connectionLost: false);
        Assert.Equal((ErrorCode.Cancelled, (string?)null), (cancelled.Code, cancelled.RuleId));

        // An act-time refusal the job only reports as a failure keeps its rule.
        var act = JobErrors.Classify(SafetyRules.Attach(new IOException("Parts with equations are outside the tested STEP scope."),
            SafetyRules.ScopeStepEquations), cancelRequested: false, connectionLost: false);
        Assert.Equal((ErrorCode.QueryFailed, SafetyRules.ScopeStepEquations), (act.Code, act.RuleId));
    }

    [Fact]
    public void A_hidden_open_refused_by_an_invisible_owner_is_marked_but_names_no_rule()
    {
        var loaded = new HiddenOpenBusyException("'C:\\a.sldprt' is already loaded invisibly in SolidWorks.") { LoadedInvisibly = true };
        Assert.Null(SafetyRules.RuleOf(loaded));
        Assert.False(new HiddenOpenBusyException().LoadedInvisibly);
    }

    internal static void Junction(string link, string target)
    {
        var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var argument in new[] { "/c", "mklink", "/J", link, target })
            start.ArgumentList.Add(argument);
        using var junction = Process.Start(start)!;
        junction.WaitForExit();
        Assert.True(junction.ExitCode == 0, junction.StandardError.ReadToEnd());
    }
}
