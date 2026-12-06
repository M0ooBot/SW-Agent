using SwAgent.Core.Safety;
using SwAgent.Host.Jobs;
using SwAgent.Win32.Files;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>
/// SPEC/11 S4a on the worker, without SolidWorks: the preflight's waiver collector, the STEP body count read back from a file,
/// disk observation by hash for paths an oplock cannot observe (§6.7 item 1) and reparse identities (§6.7 item 2).
/// </summary>
public sealed class WaiverPathTests
{
    private static readonly string[] All = ["backup", "proof", "scope"];

    [Fact]
    public void The_collector_waives_only_what_the_set_allows_and_reproduces_the_same_plan_waivers()
    {
        static SafetyWaiver[]? Collect(string[]? waivable)
        {
            var waivers = new WaiverCollector(waivable);
            waivers.TryWaive(SafetyRules.ScopeStepEquations, ["b.SLDPRT"], "b has 2 equations.");
            waivers.TryWaive(SafetyRules.ProofLiveTargetReferenced, ["a.SLDPRT"], "a is referenced.");
            waivers.TryWaive(SafetyRules.ScopeStepEquations, ["a.SLDPRT"], "a has 1 equation.");
            Assert.False(waivers.TryWaive(SafetyRules.FloorPathIdentity, ["a.SLDPRT"], "never"));
            Assert.False(waivers.TryWaive(SafetyRules.ScopeLiveTargetReadOnly, ["a.SLDPRT"], "no relaxed path"));
            return waivers.ToPlan();
        }

        Assert.Null(Collect(null));
        var first = Collect(All)!;
        Assert.Equal([SafetyRules.ProofLiveTargetReferenced, SafetyRules.ScopeStepEquations], first.Select(waiver => waiver.RuleId));
        // The act-time recheck runs the same checks with the same set: the plan's waivers come out the same.
        Assert.True(SafetyWaivers.SameAs(first, Collect(All)));
        Assert.Equal([SafetyRules.ScopeStepEquations], Collect(["scope"])!.Select(waiver => waiver.RuleId));
    }

    [Fact]
    public void A_refusal_is_waived_through_its_rule_unless_its_site_has_no_relaxed_path()
    {
        var waivers = new WaiverCollector(All);
        Assert.True(waivers.TryWaive(SafetyRules.Attach(new IOException("equations"), SafetyRules.ScopeStepEquations), "a.SLDPRT"));
        Assert.False(waivers.TryWaive(SafetyRules.MarkNoRelaxedPath(SafetyRules.Attach(new IOException("hidden"), SafetyRules.ScopeLiveTargetHidden)), "a.SLDPRT"));
        Assert.False(waivers.TryWaive(new IOException("unclassified"), "a.SLDPRT"));
        Assert.Equal("equations", Assert.Single(waivers.ToPlan()!).Message);
    }

    [Fact]
    public void Carried_waivers_enter_the_plan_only_when_the_set_allows_them()
    {
        SafetyWaiver[] carried = [new(SafetyRules.ProofWriteDiskObservation, ["E:\\part.SLDPRT"], "Not observable.")];
        Assert.Equal(SafetyRules.ProofWriteDiskObservation, Assert.Single(new WaiverCollector(All, carried).ToPlan()!).RuleId);
        Assert.Null(new WaiverCollector(["scope"], carried).ToPlan());
    }

    [Fact]
    public void The_STEP_body_count_counts_manifold_solids_with_and_without_voids()
    {
        const string text = """
            #10 = MANIFOLD_SOLID_BREP('',#11);
            #20=MANIFOLD_SOLID_BREP ( 'Body 2', #21 ) ;
            #30 = BREP_WITH_VOIDS('',#31,(#32));
            #40 = SHELL_BASED_SURFACE_MODEL('',(#41));
            /* a comment naming MANIFOLD_SOLID_BREP is not an entity */
            """;
        Assert.Equal(3, StepBodyCount.Count(text));
        Assert.Equal(0, StepBodyCount.Count("ISO-10303-21;\nEND-ISO-10303-21;"));
    }

    [Fact]
    public void An_unobservable_file_is_compared_by_hash_when_the_rule_is_waived()
    {
        var root = Directory.CreateTempSubdirectory("SwAgentHashObservation");
        var real = Directory.CreateDirectory(Path.Combine(root.FullName, "real"));
        var link = Path.Combine(root.FullName, "linked");
        try
        {
            SafetyRuleAttachmentTests.Junction(link, real.FullName);
            var watched = Path.Combine(link, "bystander.SLDPRT");
            File.WriteAllText(watched, "saved bytes");
            var token = TestContext.Current.CancellationToken;
            var unobservable = Assert.Single(ProtectedFileObservation.Unobservable([watched]));
            Assert.Contains("Reparse", unobservable.Reason, StringComparison.OrdinalIgnoreCase);

            // Without the waiver it refuses as before, saying the refusing site has no relaxed path of its own.
            var refused = Assert.Throws<FileObservationUnavailableException>(() => ProtectedFileObservation.Arm([watched], false, token));
            Assert.Equal(SafetyRules.ProofWriteDiskObservation, SafetyRules.RuleOf(refused));
            Assert.True(SafetyRules.HasNoRelaxedPath(refused));

            using var observation = ProtectedFileObservation.Arm([watched], true, token);
            observation.CaptureBaseline(token);
            Assert.Equal([watched], observation.HashedPaths);
            Assert.Empty(observation.Verify(token));
            File.WriteAllText(watched, "changed bytes");
            var finding = Assert.Single(observation.Verify(token));
            Assert.Equal(FileObservationFindingKind.MetadataChanged, finding.Kind);
            Assert.Contains("by hash only", finding.Evidence, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(link))
                Directory.Delete(link);
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void A_path_through_a_junction_is_identified_by_its_final_path_and_file_ID_before_and_after()
    {
        var root = Directory.CreateTempSubdirectory("SwAgentReparseIdentity");
        var first = Directory.CreateDirectory(Path.Combine(root.FullName, "first"));
        var second = Directory.CreateDirectory(Path.Combine(root.FullName, "second"));
        var link = Path.Combine(root.FullName, "models");
        try
        {
            SafetyRuleAttachmentTests.Junction(link, first.FullName);
            File.WriteAllText(Path.Combine(first.FullName, "part.SLDPRT"), "one");
            File.WriteAllText(Path.Combine(second.FullName, "part.SLDPRT"), "two");
            var declared = Path.Combine(link, "part.SLDPRT");
            Assert.Equal(link, ReparsePaths.Through(declared));
            Assert.Null(ReparsePaths.Through(Path.Combine(first.FullName, "part.SLDPRT")));

            // Guarded: the reparse rule refuses, overridably, on the route that has its relaxed path.
            var refused = Assert.Throws<IOException>(() => ReparsePaths.Resolve(declared, "Live part", new WaiverCollector(null)));
            Assert.Equal(SafetyRules.ProofPathReparse, SafetyRules.RuleOf(refused));
            Assert.False(SafetyRules.HasNoRelaxedPath(refused));

            var waivers = new WaiverCollector(All);
            var identity = ReparsePaths.Resolve(declared, "Live part", waivers)!;
            Assert.Equal(Path.Combine(first.FullName, "part.SLDPRT"), identity.Final, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(SafetyRules.ProofPathReparse, Assert.Single(waivers.ToPlan()!).RuleId);
            ReparsePaths.RequireSame(identity);

            // The junction now points at another folder: the same declared path names another file.
            Directory.Delete(link);
            SafetyRuleAttachmentTests.Junction(link, second.FullName);
            var moved = Assert.Throws<IOException>(() => ReparsePaths.RequireSame(identity));
            Assert.Equal(SafetyRules.FloorPathIdentity, SafetyRules.RuleOf(moved));
        }
        finally
        {
            if (Directory.Exists(link))
                Directory.Delete(link);
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void An_online_only_cloud_file_is_refused_with_a_next_step_in_every_mode()
    {
        var folder = Directory.CreateTempSubdirectory("SwAgentPlaceholder");
        try
        {
            var path = Path.Combine(folder.FullName, "part.SLDPRT");
            File.WriteAllText(path, "placeholder");
            File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Offline);
            var refused = Assert.Throws<IOException>(() => ReparsePaths.RequireHydrated(path));
            Assert.Equal(SafetyRules.ProofPathReparse, SafetyRules.RuleOf(refused));
            Assert.True(SafetyRules.HasNoRelaxedPath(refused));
            Assert.Contains("Always keep on this device", refused.Message, StringComparison.Ordinal);
            File.SetAttributes(path, FileAttributes.Normal);
            ReparsePaths.RequireHydrated(path);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void A_STEP_file_must_name_the_part_it_was_exported_from()
    {
        const string text = """
            #1 = PRODUCT('Gear ''A'' \X2\00E9\X0\','Gear','',(#2));
            #10 = MANIFOLD_SOLID_BREP('',#11);
            """;
        Assert.Equal(["Gear 'A' é"], StepBodyCount.ProductNames(text));
        var folder = Directory.CreateTempSubdirectory("swagent-step-name-");
        try
        {
            var step = Path.Combine(folder.FullName, "out.step");
            File.WriteAllText(step, "#1 = PRODUCT('pin','pin','',(#2));\n#10 = MANIFOLD_SOLID_BREP('',#11);\n");
            Assert.Equal(1, StepBodyCount.RequireMatch(step, @"C:\work\PIN.SLDPRT", 1, "pin"));
            Assert.Contains("not 'block'", Assert.Throws<IOException>(() => StepBodyCount.RequireMatch(step, @"C:\work\block.SLDPRT", 1, "block")).Message,
                StringComparison.Ordinal);
            Assert.Contains("2", Assert.Throws<IOException>(() => StepBodyCount.RequireMatch(step, @"C:\work\pin.SLDPRT", 2, "pin")).Message,
                StringComparison.Ordinal);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void A_long_waiver_target_is_marked_as_cut()
    {
        var waivers = new WaiverCollector(All);
        var path = @"C:\" + new string('a', SwAgent.Core.Ipc.SnippetWireLimits.PathLength + 10) + ".SLDPRT";
        Assert.True(waivers.TryWaive(SafetyRules.ScopeStepEquations, [path], "long"));
        var target = Assert.Single(Assert.Single(waivers.ToPlan()!).Targets);
        Assert.Equal(SwAgent.Core.Ipc.SnippetWireLimits.PathLength, target.Length);
        Assert.EndsWith("…", target, StringComparison.Ordinal);
    }

    [Fact]
    public void Export_ownership_names_documents_and_other_processes_and_refuses_a_replacement_another_process_could_hold()
    {
        string[] unresolved = ["SolidWorks PID 7: document ownership could not be inspected (busy).", @"SolidWorks PID 1: 'C:\a\holder.SLDASM': suppressed..."];
        WritePreflight.OwnershipGap[] gaps = [new("SolidWorks PID 7", OtherProcess: true), new(@"C:\a\holder.SLDASM", OtherProcess: false)];

        var waivers = new WaiverCollector(All);
        WritePreflight.RequireExportOwnership(unresolved, gaps, waivers, replacing: false);
        var waiver = Assert.Single(waivers.ToPlan()!);
        Assert.Equal([@"C:\a\holder.SLDASM", "SolidWorks PID 7"], waiver.Targets);
        Assert.Contains("Other SolidWorks processes whose documents could not be inspected: SolidWorks PID 7", waiver.Message, StringComparison.Ordinal);

        var replacing = Assert.Throws<IOException>(() => WritePreflight.RequireExportOwnership(unresolved, gaps, new WaiverCollector(All), replacing: true));
        Assert.Equal(SafetyRules.FloorForeignInstance, SafetyRules.RuleOf(replacing));
        // A document gap alone does not stop a replacement.
        WritePreflight.RequireExportOwnership(unresolved, [gaps[1]], new WaiverCollector(All), replacing: true);
        // Without the relaxed path, it refuses as not overridable.
        var guarded = Assert.Throws<IOException>(() => WritePreflight.RequireExportOwnership(unresolved, gaps, null, replacing: false));
        Assert.True(SafetyRules.HasNoRelaxedPath(guarded));
    }

    [Theory]
    [InlineData(0x9000001Au, true)]
    [InlineData(0x9000701Au, true)]
    [InlineData(0x9000F01Au, true)]
    [InlineData(0xA0000003u, false)] // mount point (junction)
    [InlineData(0xA000000Cu, false)] // symbolic link
    [InlineData(0x80000017u, false)] // WOF
    public void Cloud_files_reparse_tags_are_recognized(uint tag, bool cloud) => Assert.Equal(cloud, ReparseTags.IsCloud(tag));

    [Fact]
    public void A_hydrated_cloud_file_is_an_ordinary_path_and_one_not_on_the_device_is_not()
    {
        const string path = @"C:\Users\u\OneDrive\parts\gear.SLDPRT";
        const FileAttributes reparse = FileAttributes.Archive | FileAttributes.ReparsePoint;
        static (FileAttributes, uint?) Ordinary() => (FileAttributes.Directory, null);
        Assert.Null(ReparsePaths.Through(path, current => current == path ? (reparse, 0x9000001Au) : Ordinary()));
        Assert.Null(ReparsePaths.Through(path, current => current.EndsWith("OneDrive", StringComparison.Ordinal)
            ? (FileAttributes.Directory | FileAttributes.ReparsePoint, 0x9000101Au) : Ordinary()));
        Assert.Equal(path, ReparsePaths.Through(path, current => current == path
            ? (reparse | (FileAttributes)0x400000, 0x9000001Au) : Ordinary()));
        Assert.Equal(@"C:\Users\u\OneDrive", ReparsePaths.Through(path, current => current.EndsWith("OneDrive", StringComparison.Ordinal)
            ? (FileAttributes.Directory | FileAttributes.ReparsePoint, 0xA0000003u) : Ordinary()));
    }
}
