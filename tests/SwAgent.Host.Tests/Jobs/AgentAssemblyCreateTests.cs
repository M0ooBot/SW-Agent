using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class AgentAssemblyCreateTests
{
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public Task ReconcilesExactWorkerInputsWhenASecondOpenOrAssemblyAllocationFails(bool failOpen, int openedCount) => OnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("sw-agent-assembly-creation-");
        try
        {
            var first = Input(Path.Combine(folder.FullName, "first.fixture"));
            var second = Input(Path.Combine(folder.FullName, "second.fixture"));
            var docs = new List<ModelDoc2>();
            var directory = "original-folder";
            var app = StandIn.Create<ISldWorks>(
                ("GetDocuments", _ => docs.ToArray()),
                ("GetCurrentWorkingDirectory", _ => directory),
                ("SetCurrentWorkingDirectory", args => { directory = (string)args[0]!; return true; }),
                ("OpenDoc6", args =>
                {
                    var path = (string)args[0]!;
                    directory = Path.GetDirectoryName(path)!;
                    if (failOpen && path == second.Path)
                        throw new IOException("Second native open failed.");
                    var model = Part(path);
                    docs.Add(model);
                    return model;
                }),
                ("NewDocument", _ => throw new IOException("Native assembly allocation failed.")),
                ("CloseDoc", args => { docs.RemoveAll(model => model.GetTitle() == (string)args[0]!); return null; }));
            var findings = new List<JobFinding>();
            var opened = new List<UiDocument>();
            var observations = new Dictionary<Guid, AgentDocumentState>();
            using var identities = new UiDocumentScope();

            Assert.Throws<IOException>(() =>
            {
                foreach (var input in new[] { first, second })
                    AgentAssemblyCreate.OpenInput(app, input, identities, opened, findings.Add,
                        (document, state) => observations.Add(document.Identity, state));
                _ = app.NewDocument("assembly.template", 0, 0, 0);
            });
            Assert.Equal(openedCount, opened.Count);
            Assert.Equal("original-folder", directory);

            AgentAssemblyCreate.ReconcileFailedInputs(app, identities, retainedAssembly: null, originalActive: null,
                opened, observations, [first, second], () => true, findings.Add);
            Assert.Empty(docs);
            Assert.Empty(opened);
            Assert.Equal(openedCount, findings.Count(finding => finding.Kind == "componentInputClosed"));
        }
        finally { folder.Delete(recursive: true); }

        static AgentAssemblyCreate.Input Input(string path)
        {
            File.WriteAllText(path, "simulated native open input");
            return new(path, LivePartWritePreflight.ReadFile(path), null);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MultiConfigurationTemplateClosesOnlyWhenTheUntouchedAllocationIsProven(bool changeStamp) => OnSta(() =>
    {
        var stamp = 102;
        string[] configurations = ["Default", "Alternate"];
        var assembly = StandIn.Create<IAssemblyModel>(
            ("GetTitle", _ => "Assembly1"),
            ("GetPathName", _ => ""),
            ("GetType", _ => 2),
            ("get_Visible", _ => true),
            ("GetSaveFlag", _ => false),
            ("GetUpdateStamp", _ => stamp),
            ("GetConfigurationNames", _ => configurations),
            ("get_ConfigurationManager", _ => StandIn.Create<ConfigurationManager>(
                ("get_ActiveConfiguration", _ => StandIn.Create<Configuration>(("get_Name", _ => "Default"))))));
        var bystander = Part("C:/fixture/existing.sldprt");
        var docs = new List<ModelDoc2> { bystander, assembly };
        var closeTitles = new List<string>();
        var app = StandIn.Create<ISldWorks>(
            ("GetDocuments", _ => docs.ToArray()),
            ("get_ActiveDoc", _ => docs[^1]),
            ("CloseDoc", args =>
            {
                var title = (string)args[0]!;
                closeTitles.Add(title);
                docs.RemoveAll(model => model.GetTitle() == title);
                return null;
            }));
        using var identities = new UiDocumentScope();
        var created = identities.Identify(assembly);
        var initial = AgentDocuments.Observe(app, assembly);
        Assert.False(AgentAssemblyCreate.HasSingleConfiguration(assembly, initial.Configuration));
        if (changeStamp)
        {
            stamp++;
            Assert.Throws<IOException>(CloseUnchanged);
            Assert.Empty(closeTitles);
            Assert.Equal([bystander, assembly], docs);
        }
        else
        {
            CloseUnchanged();
            Assert.Equal("Assembly1", Assert.Single(closeTitles));
            Assert.Same(bystander, Assert.Single(docs));
        }

        void CloseUnchanged() => AgentAssemblyCreate.CloseUntouchedUnsupportedTemplate(app, identities, assembly,
            created, initial, () => { }, () => Assert.Contains(bystander, docs), CancellationToken.None);
    });

    public interface IAssemblyModel : ModelDoc2, AssemblyDoc;

    public interface IPartModel : ModelDoc2, PartDoc;

    private static ModelDoc2 Part(string path) => StandIn.Create<IPartModel>(
        ("GetTitle", _ => Path.GetFileName(path)),
        ("GetPathName", _ => path),
        ("GetType", _ => 1),
        ("get_Visible", _ => true),
        ("GetSaveFlag", _ => false),
        ("GetUpdateStamp", _ => 100),
        ("IsOpenedReadOnly", _ => true),
        ("get_ConfigurationManager", _ => StandIn.Create<ConfigurationManager>(
            ("get_ActiveConfiguration", _ => StandIn.Create<Configuration>(("get_Name", _ => "Default"))))),
        ("get_Extension", _ => StandIn.Create<ModelDocExtension>(("GetDependencies", _ => null))));

    private static Task OnSta(Action action)
    {
        var outcome = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                action();
                outcome.SetResult();
            }
            catch (Exception error) { outcome.SetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return outcome.Task.WaitAsync(TestContext.Current.CancellationToken);
    }
}
