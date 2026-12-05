using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Errors;
using SwAgent.Host.Jobs;
using SwAgent.Host.Sta;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class CheckpointInterruptionTests
{
    private static readonly string[] Configurations = ["Default"];

    public interface IPartModel : ModelDoc2, PartDoc;

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Checkpoint_stops_at_the_native_save_boundary(bool duringSave, bool cooperativeStop)
    {
        using var sta = new StaRunner("checkpoint STA", new ComMessageFilter());
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            await sta.RunAsync(() =>
            {
                var holding = true;
                var saveInvoked = false;
                var properties = StandIn.Create<CustomPropertyManager>(("GetNames", _ => null), ("get_Count", _ => 0));
                var extension = StandIn.Create<ModelDocExtension>(
                    ("get_NeedsRebuild2", _ => (int)swModelRebuildStatus_e.swModelRebuildStatus_FullyRebuilt),
                    ("GetWhatsWrongCount", _ => 0), ("ListExternalFileReferencesCount", _ => 0),
                    ("GetDependencies", _ => null), ("get_CustomPropertyManager", _ => properties),
                    ("SaveAs3", args =>
                    {
                        saveInvoked = true;
                        File.WriteAllText((string)args[0]!, "fake native checkpoint");
                        Interrupt();
                        return true;
                    }));
                var configuration = StandIn.Create<Configuration>(("get_Name", _ => "Default"));
                var manager = StandIn.Create<ConfigurationManager>(("get_ActiveConfiguration", _ => configuration));
                var part = StandIn.Create<IPartModel>(
                    ("GetType", _ => (int)swDocumentTypes_e.swDocPART),
                    ("GetUpdateStamp", _ => 20), ("get_ConfigurationManager", _ => manager),
                    ("GetPathName", _ => ""), ("GetTitle", _ => "Bevel"), ("GetSaveFlag", _ => true),
                    ("get_Visible", _ => true), ("GetConfigurationNames", _ => Configurations),
                    ("get_Extension", _ => extension), ("FirstFeature", _ => null), ("GetBodies2", _ => null));
                var app = StandIn.Create<ISldWorks>(("GetDocuments", _ => new object[] { part }), ("get_ActiveDoc", _ => part));
                var expected = AgentDocuments.Inventory(app).Single();
                var timing = new StageTiming(started: (_, stage) =>
                {
                    if (!duringSave && stage == "saveCopy")
                        Interrupt();
                });

                void Interrupt()
                {
                    if (cooperativeStop)
                        stop.Cancel();
                    else
                        holding = false;
                }

                string? checkedStage = null;
                var error = Record.Exception(() => AgentDocuments.CaptureCheckpoint(app, expected, root,
                    hidden: null!, stage =>
                    {
                        checkedStage = stage;
                        CleanupStageBudget.RequireAvailable(null, () => holding, () => !holding, stop.Token);
                    }, null, stop.Token, timing: timing));

                Assert.Equal(duringSave, saveInvoked);
                if (cooperativeStop)
                    Assert.IsType<OperationCanceledException>(error);
                else
                {
                    var stopped = Assert.IsType<CleanupStageInterrupted>(error);
                    Assert.True(stopped.InputWasReleased);
                    Assert.Equal(ErrorCode.UserBusy, stopped.Error.Code);
                }
                Assert.Equal("saveCopy", checkedStage);
                Assert.Empty(Directory.EnumerateFiles(root, "checkpoint.json", SearchOption.AllDirectories));
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
