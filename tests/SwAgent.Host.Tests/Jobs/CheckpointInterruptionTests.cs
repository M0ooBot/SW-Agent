using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Errors;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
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
    [InlineData(true, false, "saveCopy")]
    [InlineData(true, true, "saveCopy")]
    [InlineData(false, false, "readBaselineContent")]
    [InlineData(true, false, "saveCopy", ComErrors.ServerCallRetryLater)]
    [InlineData(true, false, "saveCopy", unchecked((int)0x80010108))]
    [InlineData(true, true, "saveCopy", unchecked((int)0x80010108))]
    [InlineData(true, false, "saveCopy", ComErrors.ServerFault)]
    [InlineData(true, false, "saveCopy", 0, false)]
    [InlineData(false, false, "readBaselineContent", 0, false)]
    [InlineData(true, false, "reopen")]
    [InlineData(true, true, "reopen")]
    [InlineData(true, false, "reopen", unchecked((int)0x80010108), true, true)]
    public async Task Checkpoint_stops_at_the_native_save_boundary(bool duringSave, bool cooperativeStop,
        string? throwingStage = null, int nativeError = 0, bool interrupt = true, bool wrapNativeError = false)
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
                var nativeFailure = nativeError == 0 ? new IOException("Native call failed.") :
                    Marshal.GetExceptionForHR(nativeError, new IntPtr(-1))!;
                if (wrapNativeError)
                    nativeFailure = new IOException("Native reopen failed.", nativeFailure);
                var hiddenHost = new FailedReopen(() =>
                {
                    Interrupt();
                    return nativeFailure;
                });
                var hidden = new HiddenDoc<ModelDoc2>(hiddenHost, new RecordingJournal([]), new LeftoverDocuments(),
                    new UnrestoredVisibility(), new TestLog(), TimeProvider.System);

                var properties = StandIn.Create<CustomPropertyManager>(("GetNames", _ => null), ("get_Count", _ => 0));
                var extension = StandIn.Create<ModelDocExtension>(
                    ("get_NeedsRebuild2", _ => (int)swModelRebuildStatus_e.swModelRebuildStatus_FullyRebuilt),
                    ("GetWhatsWrongCount", _ => 0), ("ListExternalFileReferencesCount", _ => 0),
                    ("GetDependencies", _ => null), ("get_CustomPropertyManager", _ => properties),
                    ("SaveAs3", args =>
                    {
                        saveInvoked = true;
                        File.WriteAllText((string)args[0]!, "fake native checkpoint");
                        if (throwingStage != "reopen")
                            Interrupt();
                        if (throwingStage == "saveCopy")
                            throw nativeFailure;
                        return true;
                    }));
                var configuration = StandIn.Create<Configuration>(("get_Name", _ => "Default"));
                var manager = StandIn.Create<ConfigurationManager>(("get_ActiveConfiguration", _ => configuration));
                var part = StandIn.Create<IPartModel>(
                    ("GetType", _ => (int)swDocumentTypes_e.swDocPART),
                    ("GetUpdateStamp", _ => 20), ("get_ConfigurationManager", _ => manager),
                    ("GetPathName", _ => ""), ("GetTitle", _ => "Bevel"), ("GetSaveFlag", _ => true),
                    ("get_Visible", _ => true), ("GetConfigurationNames", _ => Configurations),
                    ("get_Extension", _ => extension), ("FirstFeature", _ =>
                    {
                        if (throwingStage != "readBaselineContent")
                            return null;
                        Interrupt();
                        throw nativeFailure;
                    }), ("GetBodies2", _ => null));
                var app = StandIn.Create<ISldWorks>(("GetDocuments", _ => new object[] { part }), ("get_ActiveDoc", _ => part));
                var expected = AgentDocuments.Inventory(app).Single();
                var timing = new StageTiming(started: (_, stage) =>
                {
                    if (!duringSave && stage == "saveCopy")
                        Interrupt();
                });

                void Interrupt()
                {
                    if (!interrupt)
                        return;
                    if (cooperativeStop)
                        stop.Cancel();
                    else
                        holding = false;
                }

                string? checkedStage = null;
                var error = Record.Exception(() => AgentDocuments.CaptureCheckpoint(app, expected, root,
                    hidden, stage =>
                    {
                        checkedStage = stage;
                        CleanupStageBudget.RequireAvailable(null, () => holding, () => !holding, stop.Token);
                    }, null, stop.Token, timing: timing));

                Assert.Equal(duringSave, saveInvoked);
                Assert.Equal(throwingStage == "reopen", hiddenHost.OpenInvoked);
                if (ComErrors.IsDisconnect(nativeError) || nativeError == ComErrors.ServerFault)
                {
                    Assert.Same(nativeFailure, error);
                    Assert.Equal(nativeError == ComErrors.ServerFault ? ErrorCode.SwFaulted : ErrorCode.SwLost,
                        JobErrors.Classify(error!, stop.IsCancellationRequested, connectionLost: false).Code);
                }
                else if (!interrupt)
                    Assert.Same(nativeFailure, error);
                else if (cooperativeStop)
                    Assert.IsType<OperationCanceledException>(error);
                else
                {
                    var stopped = Assert.IsType<CleanupStageInterrupted>(error);
                    Assert.True(stopped.InputWasReleased);
                    Assert.Equal(ErrorCode.UserBusy, stopped.Error.Code);
                }
                Assert.Equal(throwingStage ?? "saveCopy", checkedStage);
                Assert.Empty(Directory.EnumerateFiles(root, "checkpoint.json", SearchOption.AllDirectories));
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class FailedReopen(Func<Exception> fail) : IHiddenDocHost<ModelDoc2>
    {
        internal bool OpenInvoked { get; private set; }
        public bool GetDocumentVisible(int type) => false;
        public void SetDocumentVisible(bool visible, int type) { }
        public IReadOnlyList<OpenDocument> OpenDocuments() => [];
        public IReadOnlyList<(string Held, string Holder)> ReferencedByVisibleDocuments() => [];
        public IReadOnlyList<string> Dependencies(string path) => [];

        public ModelDoc2? Open(string path, int type, out int errors, out int warnings)
        {
            OpenInvoked = true;
            throw fail();
        }

        public string PathOf(ModelDoc2 document) => throw new NotSupportedException();
        public void Release(ModelDoc2 document) { }
        public void QuitDoc(string name) => throw new NotSupportedException();
        public void CollectReleasedWrappers() { }
    }
}
