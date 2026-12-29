using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Journal;

namespace SwAgent;

/// <summary>
/// The seam between <see cref="Kit"/> and the worker that runs it: <see cref="Kit"/> reaches
/// SolidWorks only through this. The worker installs one for each job, on its SolidWorks (STA)
/// thread, for the duration of the job; queries cannot reach it.
/// </summary>
public interface IKitRuntime
{
    /// <summary>The attached SolidWorks. Use it only on the thread the job runs on.</summary>
    ISldWorks App { get; }

    /// <summary>The job's cancellation token, set by <c>sw_cancel</c>. Every <see cref="Kit"/> call checks it.</summary>
    CancellationToken Cancel { get; }

    /// <summary>The job's caller: how path strings are read and paths are rendered.</summary>
    CallerContext Caller { get; }

    /// <summary>
    /// Opens a closed document hidden and read-only, runs <paramref name="read"/> on it, and closes
    /// it and everything it dragged in, restoring <c>DocumentVisible</c>; every step is journaled
    /// so a killed worker's successor can undo it.
    /// </summary>
    /// <typeparam name="T">What <paramref name="read"/> returns; plain data, never a COM object.</typeparam>
    /// <param name="path">The document.</param>
    /// <param name="read">The work to do on the open document.</param>
    /// <returns>What <paramref name="read"/> returned.</returns>
    T WithHidden<T>(SwPath path, Func<ModelDoc2, T> read);

    /// <summary>
    /// Reads the invisible model of a resolved component owned by a visible assembly.
    /// The worker protects the borrowed model through the shared hidden-open gate.
    /// </summary>
    /// <typeparam name="T">Plain result data.</typeparam>
    /// <param name="path">The saved model path.</param>
    /// <param name="read">The in-place read.</param>
    /// <param name="result">The result when a model was borrowed.</param>
    /// <returns>Whether the read ran on a borrowed model.</returns>
    bool TryWithLoadedComponent<T>(SwPath path, Func<ModelDoc2, T> read, [MaybeNullWhen(false)] out T result)
    {
        result = default;
        return false;
    }
}

/// <summary>The document reads of a full-API job are limited to its verified scope.</summary>
internal interface IScopedKitRuntime : IKitRuntime
{
    ModelDoc2? FindOpenDocument(string titleSubstring);

    Feature? FindFeature(ModelDoc2 document, string name);

    void WithTemporaryUi(ModelDoc2 document, Feature? feature, int mark, Action read);

    T WithDocument<T>(SwPath path, Func<ModelDoc2, T> read);

    IReadOnlyList<DocInfo> OpenDocuments();

    IReadOnlyList<RefInfo> References(SwPath path, Traverse traverse, bool search);
}

/// <summary>
/// A full-API job without a verified scope: an observed read (SPEC/11 §6.1). Its Kit calls see the whole session, as a plain
/// query does, and <c>Kit.Read.Health</c> is available; documents are read in place or opened hidden without resolving anything.
/// </summary>
internal interface ISessionKitRuntime : IScopedKitRuntime
{
}

/// <summary>The host's hold over one of Kit's own walks; <see cref="Between"/> is a point where it may give it back.</summary>
internal interface IKitWalkHold : IDisposable
{
    void Between();
}

/// <summary>A runtime that speeds up Kit's own walks; null when this job's walks run as they are.</summary>
internal interface IKitWalkHolder
{
    IKitWalkHold? HoldWalk();
}

/// <summary>Limits an observed query to the measured active configuration.</summary>
internal interface IObservedKitRuntime : IScopedKitRuntime
{
    void RequireConfiguration(string configuration);
}

/// <summary>The narrower document export capability installed only for an approved write.</summary>
internal interface IDocumentImportRuntime : IKitRuntime
{
    void ImportStepPart(SwPath source, SwPath destination);
}

internal interface IDocumentExportRuntime : IKitRuntime
{
    void Export(SwPath source, SwPath destination);
}

/// <summary>Reserved for worker runtimes with a specific application preference grant.</summary>
internal interface IPreferenceRuntime : IKitRuntime
{
    void WithPreference(PreferenceType type, int id, JsonElement value, Action action);
}

/// <summary>Installed only for an approved file-profile edit on a worker-owned private part.</summary>
internal interface IClosedPartEditRuntime : IKitRuntime
{
    void EditClosedPart(SwPath source, Action<ClosedPartEditor> edit);
    IDisposable BeginBatch(ClosedPartEditor document);
    void SetDrivingDimension(ClosedPartEditor document, string name, double metres);
    void Save(ClosedPartEditor document);
}

/// <summary>The capability to edit one live part without publishing a file.</summary>
internal interface ILivePartEditRuntime : IKitRuntime
{
    void EditOpenPart(SwPath source, Action<LivePartEditor> edit);
    IDisposable BeginBatch(LivePartEditor document);
    void SetDrivingDimension(LivePartEditor document, string name, double metres);
}

/// <summary>Installed for a negotiated edit that supplies its exact model through the script context.</summary>
internal interface IModelBatchRuntime : IKitRuntime
{
    IDisposable BeginBatch(ModelDoc2 document);
}

internal interface ILivePartSaveRuntime : IKitRuntime
{
    void SaveOpenPart(SwPath source);
}

/// <summary>Stages the exact model exposed through the negotiated closed-edit route.</summary>
internal interface IAgentNativeSaveRuntime : IKitRuntime
{
    void Save(ModelDoc2 document);
}

internal interface IFirstSaveOwnedRuntime : IKitRuntime
{
    void FirstSaveOwned(string documentRef, SwPath destination);
}

internal interface IFirstSavePartRuntime : IKitRuntime
{
    void FirstSaveOpenPart(string untitledTitle, SwPath destination);
}

internal interface IClosedPartUpgradeRuntime : IKitRuntime
{
    void UpgradeClosedPart(SwPath source);
}

internal interface IOpenPartUpgradeRuntime : IKitRuntime
{
    void UpgradeOpenPartVersion(SwPath source);
}

internal interface IClosedPartSplitRuntime : IKitRuntime
{
    void SplitClosedPartConfigurations(SwPath master, SwPath outputFolder, string nameFormat);
}

/// <summary>Additional checked feature-tree operations for approved, privately owned closed parts.</summary>
internal interface IClosedPartFeatureEditRuntime : IKitRuntime
{
    void Rename(ClosedPartEditor document, string currentName, string newName);
    void GroupInFolder(ClosedPartEditor document, string featureName, string folderName);
}
