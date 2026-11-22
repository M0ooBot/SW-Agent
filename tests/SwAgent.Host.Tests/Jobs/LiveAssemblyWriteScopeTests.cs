using SwAgent.Host.Jobs;
using SwAgent.Win32.Files;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class LiveAssemblyWriteScopeTests
{
    private const string Parent = @"C:\models\parent.SLDASM";
    private const string ChildA = @"C:\models\first.SLDPRT";
    private const string ChildB = @"C:\models\second.SLDPRT";
    private const string Drawing = @"C:\models\drawing.SLDDRW";

    private static readonly string[] Paths = [Parent, ChildA, ChildB];
    private static readonly DocumentWritePreflight.Target[] States =
    [
        new(Parent, DocumentWritePreflight.State.Visible, SavedPath: Parent),
        new(ChildA, DocumentWritePreflight.State.Loaded, SavedPath: ChildA),
        new(ChildB, DocumentWritePreflight.State.Loaded, SavedPath: ChildB),
    ];
    private static readonly WriteOwnership.Inventory Owned = new(42, DateTimeOffset.UnixEpoch,
        [new(Parent, "Parent", true), new(ChildA, "First", false), new(ChildB, "Second", false)],
        [Parent], [(ChildA, Parent), (ChildB, Parent)], []);

    [Fact]
    public void Only_one_protected_parent_can_own_the_two_targets()
    {
        LiveAssemblyWriteScope.RequireInPlaceOwnership(Paths, States, Owned);
        var blocked = Owned with
        {
            Documents = [.. Owned.Documents, new(Drawing, "Drawing", true)],
            References = [.. Owned.References, (ChildA, Drawing)],
        };
        var problem = Assert.Throws<IOException>(() => LiveAssemblyWriteScope.RequireInPlaceOwnership(Paths, States, blocked));
        Assert.Contains(Drawing, problem.Message);
        Assert.Contains(Parent, problem.Message);
    }

    [Fact]
    public void In_place_recovery_refuses_an_unrecognized_file_and_can_put_back_exact_bytes()
    {
        var temporary = Directory.CreateTempSubdirectory("sw-agent-child-exchange-");
        try
        {
            var target = Path.Combine(temporary.FullName, "target.bin");
            var archive = Path.Combine(temporary.FullName, "archive.bin");
            var staged = Path.Combine(temporary.FullName, "staged.bin");
            File.WriteAllText(target, "original");
            File.WriteAllText(archive, "original");
            File.WriteAllText(staged, "replacement");
            using var folder = OutputDirectory.Pin(temporary.FullName, FileObjectIdentity.ReadDirectory(temporary.FullName));
            var original = LivePartWritePreflight.ReadFile(target);
            var expected = LivePartWritePreflight.ReadFile(staged);
            var observed = LoadedAssemblyFileExchange.Replace(folder, "target.bin", staged, original, expected);
            Assert.Equal(original.Identity, observed.Identity);
            Assert.Equal(expected.Sha256, observed.Sha256);
            Assert.Throws<IOException>(() => LoadedAssemblyFileExchange.Replace(folder, "target.bin", staged, original, expected));
            Assert.Equal(observed, LivePartWritePreflight.ReadFile(target));
            var recovered = LoadedAssemblyFileExchange.Replace(folder, "target.bin", archive, observed, LivePartWritePreflight.ReadFile(archive));
            Assert.Equal(original, recovered);
        }
        finally { temporary.Delete(recursive: true); }
    }
}
