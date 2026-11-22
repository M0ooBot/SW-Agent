using System.ComponentModel;
using System.Runtime.InteropServices;
using SwAgent.Core.Ipc;
using SwAgent.Win32.Files;
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class DocumentWritePreflightTests
{
    [Fact]
    public void Inventory_distinguishes_live_document_ownership_and_unloaded_components()
    {
        const string visible = @"C:\models\visible.sldprt";
        const string loaded = @"C:\models\loaded.sldprt";
        const string hidden = @"C:\models\hidden.sldprt";
        const string lightweight = @"C:\models\lightweight.sldprt";
        const string parent = @"C:\models\parent.sldasm";
        var inventory = new WriteOwnership.Inventory(10, DateTimeOffset.UnixEpoch,
            [new(visible, "visible", true), new(loaded, "loaded", false), new(hidden, "hidden", false),
                new("", "Part1", true), new("", "Part2", true), new("", "PART2", false)],
            [], [(loaded, parent)], [new(lightweight, parent, "lightweight")]);

        var targets = DocumentWritePreflight.Classify([visible, loaded, hidden, lightweight, "doc:part1", "doc:part2",
            "doc:closed"], inventory.Pid, [inventory], []);

        Assert.Equal([DocumentWritePreflight.State.Visible, DocumentWritePreflight.State.Loaded,
            DocumentWritePreflight.State.Hidden, DocumentWritePreflight.State.Unloaded,
            DocumentWritePreflight.State.Untitled, DocumentWritePreflight.State.AmbiguousUntitled,
            DocumentWritePreflight.State.Missing], targets.Select(target => target.State));
        Assert.Contains(parent, targets[1].Display);
        Assert.Contains(parent, targets[3].Display);
    }

    [Fact]
    public void Peer_ownership_and_incomplete_inspection_do_not_report_a_closed_target()
    {
        const string held = @"C:\models\held.sldprt";
        const string unknown = @"C:\models\unknown.sldprt";
        var attached = new WriteOwnership.Inventory(10, DateTimeOffset.UnixEpoch, [], [], [], []);
        var peer = new WriteOwnership.Inventory(11, DateTimeOffset.UnixEpoch, [new(held, "Held", true)], [], [], []);

        var targets = DocumentWritePreflight.Classify([held, unknown], attached.Pid, [attached, peer], ["PID 12 could not be inspected."]);

        Assert.Equal(DocumentWritePreflight.State.Foreign, targets[0].State);
        Assert.Contains("SolidWorks PID 11", targets[0].Display);
        Assert.Equal(DocumentWritePreflight.State.Unknown, targets[1].State);
        Assert.Contains("PID 12", targets[1].Display);
    }

    [Fact]
    public void Scoped_study_inventory_refuses_native_aliases_and_allows_an_independent_visible_source()
    {
        var folder = Directory.CreateTempSubdirectory("SwAgentStudyPeer");
        try
        {
            var source = Path.Combine(folder.FullName, "visible-source.fixture");
            var privateCopy = Path.Combine(folder.FullName, "private-copy.fixture");
            var alias = Path.Combine(folder.FullName, "user-alias.fixture");
            File.WriteAllText(source, "visible model fixture");
            File.WriteAllText(privateCopy, "distinct private copy fixture");
            if (!CreateHardLink(alias, privateCopy, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            var physical = FileObjectIdentity.Read(privateCopy);
            var current = new WriteOwnership.Inventory(10, DateTimeOffset.UnixEpoch, [new(source, "Source", true)], [], [], []);
            var owned = new InstanceRef(11, DateTimeOffset.UnixEpoch);
            var scope = new StudyPeerScope(owned, [new(privateCopy, new(physical.Volume, physical.Low, physical.High))]);
            var peer = WriteOwnership.ReadScoped(scope);
            Assert.True(peer.StudyScoped);

            var observed = DocumentWritePreflight.Classify([source, privateCopy, alias], current.Pid, [current, peer], []);
            Assert.Equal([DocumentWritePreflight.State.Visible, DocumentWritePreflight.State.Foreign,
                DocumentWritePreflight.State.Foreign], observed.Select(target => target.State));

            File.Delete(privateCopy);
            File.WriteAllText(privateCopy, "replaced private object");
            Assert.Throws<IOException>(() => WriteOwnership.ReadScoped(scope));

            var scopePath = Path.Combine(folder.FullName, StudyPeerScope.FileName);
            new StudyPeerScope(owned, []).Publish(scopePath);
            var idle = StudyPeerScope.Read(scopePath);
            Assert.NotNull(idle);
            Assert.Equal(owned, idle.Instance);
            Assert.Empty(WriteOwnership.ReadScoped(idle).Documents);
            var after = Assert.Single(DocumentWritePreflight.Classify([alias], current.Pid, [current, WriteOwnership.ReadScoped(idle)], []));
            Assert.Equal(DocumentWritePreflight.State.Closed, after.State);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void A_peers_as_saved_component_reference_is_reported_as_unloaded()
    {
        const string part = @"C:\models\component.sldprt";
        const string assembly = @"C:\models\parent.sldasm";
        var attached = new WriteOwnership.Inventory(10, DateTimeOffset.UnixEpoch, [], [], [], []);
        var peer = new WriteOwnership.Inventory(11, DateTimeOffset.UnixEpoch, [], [], [], [new(part, assembly, "suppressed")]);

        var target = Assert.Single(DocumentWritePreflight.Classify([part], attached.Pid, [attached, peer], []));
        var refusal = DocumentWritePreflight.Refusal("modifies-models", [target]);

        Assert.Equal(DocumentWritePreflight.State.ForeignUnloaded, target.State);
        Assert.Contains($"as-saved reference to a suppressed component of '{assembly}' in SolidWorks PID 11", refusal);
        Assert.DoesNotContain("held", refusal);
    }

    [Fact]
    public void A_closed_only_package_identifies_the_target_and_gives_close_first_guidance()
    {
        var target = new DocumentWritePreflight.Target("component", DocumentWritePreflight.State.Loaded, "'parent'");

        var refusal = DocumentWritePreflight.Refusal("modifies-models", [target], closedTargetsOnly: true);

        Assert.Contains("This package requires closed file targets", refusal);
        Assert.Contains("Close each target or its owning document first", refusal);
        Assert.Contains("'component' (loaded by 'parent')", refusal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Live_edit_refusal_names_observed_referencing_documents_that_a_restore_may_displace(bool visible)
    {
        const string component = @"C:\models\child.sldprt";
        const string dirty = @"C:\models\dirty-parent.sldasm";
        const string clear = @"C:\models\clear-flag-parent.sldasm";
        const string declared = @"C:\models\declared-parent.sldasm";
        const string unrelated = @"C:\models\unrelated.sldasm";
        var inventory = new WriteOwnership.Inventory(10, DateTimeOffset.UnixEpoch,
            [new(component, "child", visible), new(declared, "declared-parent", true), new("", "Assembly1", true)],
            [dirty, declared, unrelated], [(component, dirty), (component, clear), (component, "Assembly1"),
                (component, declared), (component, dirty.ToUpperInvariant())], []);
        var targets = DocumentWritePreflight.Classify([component, declared.ToUpperInvariant()], inventory.Pid, [inventory], []);

        var refusal = DocumentWritePreflight.Refusal("edits-open-document", targets,
            referencingDocuments: () => DocumentWritePreflight.DescribeReferencingDocuments(targets, inventory));

        Assert.Contains("needs a verified backup route", refusal);
        var observedParents = Assert.Single(refusal!.Split("Referencing documents outside the declared targets:")
            .Skip(1));
        Assert.Contains($"'{dirty}' (save flag set)", observedParents);
        Assert.Contains($"'{clear}'", observedParents);
        Assert.Contains("'Assembly1' (untitled)", observedParents);
        Assert.DoesNotContain(declared, observedParents, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(unrelated, observedParents, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, observedParents.Split(dirty, StringSplitOptions.None).Length - 1);
        Assert.Contains("if a restore would close or reload", observedParents);

        var export = DocumentWritePreflight.Refusal("writes-new-files", targets,
            referencingDocuments: () => throw new InvalidOperationException("Export should skip parent inspection."));
        Assert.Contains("Live export", export);
        Assert.DoesNotContain("Referencing documents outside", export);
    }

    [Fact]
    public void Inaccessible_parent_identity_keeps_the_live_write_refusal()
    {
        var child = new DocumentWritePreflight.Target("child", DocumentWritePreflight.State.Visible);
        var refusal = DocumentWritePreflight.Refusal("edits-open-document", [child],
            referencingDocuments: () => throw new IOException("Parent disappeared during inspection."));

        Assert.Contains("needs a verified backup route", refusal);
        Assert.Contains("identities could not be verified", refusal);
    }

    [Fact]
    public void Mixed_targets_are_reported_together_and_closed_targets_keep_the_file_route()
    {
        var open = new DocumentWritePreflight.Target("open", DocumentWritePreflight.State.Visible);
        var closed = new DocumentWritePreflight.Target("closed", DocumentWritePreflight.State.Closed);

        var refusal = DocumentWritePreflight.Refusal("modifies-models", [open, closed]);

        Assert.Contains("'open' (visible open document)", refusal);
        Assert.Contains("'closed' (closed file)", refusal);
        Assert.Null(DocumentWritePreflight.Refusal("modifies-models", [closed]));
        Assert.Contains("requires an unambiguous live target", DocumentWritePreflight.Refusal("edits-open-document", [closed]));
    }

    [Theory]
    [InlineData("edits-open-document", "Visible", "backup route")]
    [InlineData("modifies-models", "Loaded", "distinct live and disk states")]
    [InlineData("writes-new-files", "Visible", "preserving the source path")]
    [InlineData("writes-new-files", "Untitled", "identity remap")]
    public void Refusal_names_the_missing_evidence(string effect, string state, string expected) =>
        Assert.Contains(expected, DocumentWritePreflight.Refusal(effect,
            [new("source", Enum.Parse<DocumentWritePreflight.State>(state))]));

    [Fact]
    public void Assembly_save_names_dirty_loaded_descendants_outside_the_declared_targets()
    {
        const string assembly = @"C:\models\assembly.sldasm";
        const string subassembly = @"C:\models\subassembly.sldasm";
        const string component = @"C:\models\component.sldprt";
        const string nestedComponent = @"C:\models\nested.sldprt";
        const string unrelated = @"C:\models\unrelated.sldprt";
        const string unloaded = @"C:\models\unloaded.sldprt";
        var inventory = new WriteOwnership.Inventory(10, DateTimeOffset.UnixEpoch,
            [new(assembly, "assembly", true)], [assembly, component, nestedComponent, unrelated, unloaded],
            [(component, assembly), (subassembly, assembly), (nestedComponent, assembly)],
            [new(unloaded, assembly, "suppressed")]);

        var targets = DocumentWritePreflight.Classify([assembly, component.ToUpperInvariant()], inventory.Pid, [inventory], []);
        var refusal = DocumentWritePreflight.DirtyAssemblyComponents(targets, inventory,
            _ => throw new InvalidOperationException("The visible assembly already has an inventory."));

        Assert.Equal($"Assembly save refused. '{assembly}' has dirty loaded components outside the declared targets: '{nestedComponent}'.", refusal);
        var loadedTarget = DocumentWritePreflight.Classify([subassembly], inventory.Pid, [inventory], []);
        Assert.Equal($"Assembly save refused. '{subassembly}' has dirty loaded components outside the declared targets: '{nestedComponent}'.",
            DocumentWritePreflight.DirtyAssemblyComponents(loadedTarget, inventory, selected =>
            {
                Assert.Equal(subassembly, selected);
                return [nestedComponent];
            }));
    }

    [Fact]
    public void A_declared_physical_alias_covers_the_dirty_loaded_component()
    {
        const string assembly = @"C:\models\assembly.sldasm";
        var folder = Directory.CreateTempSubdirectory("SwAgentDeclaredAlias");
        try
        {
            var component = Path.Combine(folder.FullName, "physical.bin");
            var alias = Path.Combine(folder.FullName, "alias.bin");
            File.WriteAllText(component, "Synthetic file identity for the inventory.");
            if (!CreateHardLink(alias, component, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastPInvokeError());

            var inventory = new WriteOwnership.Inventory(10, DateTimeOffset.UnixEpoch,
                [new(assembly, "assembly", true)], [component], [(component, assembly)], []);
            var targets = DocumentWritePreflight.Classify([assembly, alias], inventory.Pid, [inventory], []);
            Assert.Equal(DocumentWritePreflight.State.Loaded, targets[1].State);
            Assert.Null(DocumentWritePreflight.DirtyAssemblyComponents(targets, inventory,
                _ => throw new InvalidOperationException("The visible assembly already has an inventory.")));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void Referencing_document_report_excludes_a_declared_parent_under_a_physical_alias()
    {
        const string child = @"C:\models\child.sldprt";
        const string otherParent = @"C:\models\other-parent.sldasm";
        var folder = Directory.CreateTempSubdirectory("SwAgentParentAlias");
        try
        {
            var parent = Path.Combine(folder.FullName, "physical.bin");
            var alias = Path.Combine(folder.FullName, "alias.bin");
            File.WriteAllText(parent, "Synthetic file identity for the inventory.");
            if (!CreateHardLink(alias, parent, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastPInvokeError());

            var inventory = new WriteOwnership.Inventory(10, DateTimeOffset.UnixEpoch,
                [new(child, "child", true), new(parent, "parent", true)], [parent],
                [(child, alias), (child, otherParent)], []);
            var targets = DocumentWritePreflight.Classify([child, parent], inventory.Pid, [inventory], []);

            var refusal = DocumentWritePreflight.Refusal("modifies-models", targets,
                referencingDocuments: () => DocumentWritePreflight.DescribeReferencingDocuments(targets, inventory));

            Assert.Contains($"Referencing documents outside the declared targets: '{otherParent}'.", refusal);
            Assert.DoesNotContain(alias, refusal);
        }
        finally { folder.Delete(recursive: true); }
    }

#pragma warning disable SYSLIB1054 // Built-in marshalling keeps this test helper safe-code only.
    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string alias, string source, IntPtr reserved);
#pragma warning restore SYSLIB1054

    [Theory]
    [InlineData("modifies-models", true, "Visible", "requires closed file targets")]
    [InlineData("modifies-models", false, "Closed", "mixes live documents and file targets")]
    [InlineData("modifies-models", false, "Foreign", "held by another SolidWorks instance")]
    [InlineData("edits-open-document", false, "Visible", "backup route")]
    [InlineData("writes-new-files", false, "Visible", "Live export")]
    public void Dirty_assembly_component_inspection_follows_ownership_and_only_applies_to_assembly_saves(
        string effect, bool closedTargetsOnly, string secondState, string expected)
    {
        DocumentWritePreflight.Target[] targets = [new("assembly", DocumentWritePreflight.State.Visible),
            new("other", Enum.Parse<DocumentWritePreflight.State>(secondState))];
        var refusal = DocumentWritePreflight.Refusal(effect, targets, closedTargetsOnly: closedTargetsOnly,
            dirtyAssemblyComponents: () => throw new InvalidOperationException("Should defer to the higher priority refusal."));

        Assert.Contains(expected, refusal);
    }
}
