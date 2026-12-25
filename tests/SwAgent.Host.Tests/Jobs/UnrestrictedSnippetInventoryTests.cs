using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Safety;
using SwAgent.Host.Connection;
using SwAgent.Host.Jobs;
using SwAgent.Host.Tests.Interop;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>
/// The unrestricted act over stand-ins (SPEC/11 §7.3): one inventory before the snippet, the refusal of a target closed after
/// preflight, and the disk copies finished and in the manifest before the act boundary.
/// </summary>
public sealed class UnrestrictedSnippetInventoryTests
{
    private static readonly DateTimeOffset Started = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    private const string ChangeId = "c_01M94WR4QPB5WRQMK53ZA9QY14";

    [Fact]
    public void One_inventory_serves_the_act_and_the_copies_are_complete_before_Acting() => SolidWorksEventsTests.OnSta(() =>
    {
        using var session = new FakeSession("target", "dirty");
        session["dirty"].Dirty = true;
        var request = session.Request("target");
        var manifest = Path.Combine(session.Data.BackupsDir, ChangeId, UnrestrictedCopies.FileName);
        var inventoriesAtActing = 0;
        int[] stampReadsAtActing = [];
        JsonNode? written = null;

        var receipt = session.Act(request, boundary =>
        {
            if (boundary != ChangeBoundary.Acting)
                return;
            inventoriesAtActing = session.Inventories;
            stampReadsAtActing = [session["target"].StampReads, session["dirty"].StampReads];
            written = JsonNode.Parse(File.ReadAllText(manifest));
            foreach (var copy in written!["disk"]!.AsArray())
                Assert.Equal(copy!["sha256"]!.GetValue<string>(),
                    Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(copy["copy"]!.GetValue<string>()))));
        });

        Assert.Equal(1, inventoriesAtActing);
        Assert.Equal([2, 2], stampReadsAtActing); // the inventory's own check that the document did not change under it
        Assert.Equal(2, written!["disk"]!.AsArray().Count);
        Assert.True(File.Exists(Assert.Single(written["live"]!.AsArray())!["copy"]!.GetValue<string>()));
        Assert.Equal("verified", receipt["stage"]!.GetValue<string>());
    });

    [Fact]
    public void A_target_closed_after_preflight_is_refused_before_anything_is_copied() => SolidWorksEventsTests.OnSta(() =>
    {
        using var session = new FakeSession("target", "other");
        var request = session.Request("target");
        session.Close("target");
        var boundaries = new List<ChangeBoundary>();

        var error = Assert.Throws<IOException>(() => session.Act(request, boundaries.Add));

        Assert.Equal(SafetyRules.PlumbingScopeDrift, error.Data[SafetyRules.DataKey]);
        Assert.Empty(boundaries);
        Assert.False(Directory.Exists(Path.Combine(session.Data.BackupsDir, ChangeId)));
    });

    private sealed class Holding : IWriteInputHold
    {
        public bool IsHolding => true;
        public bool WasReleasedByUser => false;
    }

    private sealed class Point : IConnectionPoint
    {
        public void GetConnectionInterface(out Guid pIID) => throw new NotSupportedException();
        public void GetConnectionPointContainer(out IConnectionPointContainer ppCPC) => throw new NotSupportedException();
        public void Advise(object pUnkSink, out int pdwCookie) => pdwCookie = 1;
        public void Unadvise(int dwCookie) { }
        public void EnumConnections(out IEnumConnections ppEnum) => throw new NotSupportedException();
    }

    private sealed class FakeSession : IDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("SwAgentOneInventory");
        private readonly List<FakeDocument> _documents;
        private readonly ISldWorks _app;

        internal FakeSession(params string[] names)
        {
            _documents = [.. names.Select(name => new FakeDocument(name, Path.Combine(_folder.FullName, name + ".SLDPRT")))];
            Data = new DataRoot(Path.Combine(_folder.FullName, "data"));
            Directory.CreateDirectory(Data.Root);
            _app = StandIn.Create<SolidWorksEventsTests.IComApp>(
                ("GetDocuments", _ =>
                {
                    Inventories++;
                    return _documents.Select(document => (object)document.Model).ToArray();
                }),
                ("get_ActiveDoc", _ => null),
                ("GetDocumentVisible", _ => true),
                ("GetCurrentWorkingDirectory", _ => @"C:\Work"),
                ("FindConnectionPoint", args =>
                {
                    args[1] = new Point();
                    return null;
                }));
        }

        internal DataRoot Data { get; }
        internal int Inventories { get; private set; }
        internal FakeDocument this[string name] => _documents.Single(document => document.Name == name);

        internal void Close(string name) => _documents.Remove(this[name]);

        internal UnrestrictedSnippetActRequest Request(string target)
        {
            var states = AgentDocuments.Inventory(_app);
            var chosen = states.Single(state => state.Path == this[target].FilePath);
            var request = new UnrestrictedSnippetRequest(new(4242, Started), "worker-1", "ctx.SetResult(1);", "Fix a dimension.",
                [chosen.Path], null, [], 10, "session-1");
            var plan = new UnrestrictedSnippetPlan(request, "34.1.1", [chosen], [], states);
            Inventories = 0;
            foreach (var document in _documents)
                document.StampReads = 0;
            return new(ChangeId, "session-1", Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);
        }

        internal JsonObject Act(UnrestrictedSnippetActRequest request, Action<ChangeBoundary> boundary) =>
            new UnrestrictedSnippetAct(request, new AttachedInstance(4242, Started, "34.1.1", _app), Data, new Holding(), boundary,
                (_, _) => null, _ => false, _ => { }, CancellationToken.None).Run();

        public void Dispose() => _folder.Delete(recursive: true);
    }

    private sealed class FakeDocument
    {
        internal FakeDocument(string name, string path)
        {
            Name = name;
            FilePath = path;
            File.WriteAllText(path, name);
            Model = StandIn.Create<ModelDoc2>(
                ("GetPathName", _ => FilePath),
                ("GetTitle", _ => Name + ".SLDPRT"),
                ("GetType", _ => 1),
                ("get_Visible", _ => true),
                ("GetSaveFlag", _ => Dirty),
                ("GetUpdateStamp", _ =>
                {
                    StampReads++;
                    return 7;
                }),
                ("get_ConfigurationManager", _ => StandIn.Create<ConfigurationManager>(
                    ("get_ActiveConfiguration", _ => StandIn.Create<Configuration>(("get_Name", _ => "Default"))))),
                ("GetActiveSketch2", _ => throw Marshal.GetExceptionForHR(unchecked((int)0x80004005))!), // no health in a stand-in
                ("get_Extension", _ => StandIn.Create<ModelDocExtension>(("SaveAs3", args =>
                {
                    File.WriteAllText((string)args[0]!, "live");
                    return true;
                }))));
        }

        internal string Name { get; }
        internal string FilePath { get; }
        internal ModelDoc2 Model { get; }
        internal bool Dirty { get; set; }
        internal int StampReads { get; set; }
    }
}
