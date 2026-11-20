using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Internal;

namespace SwAgent.Host.Documents;

internal sealed record UiDocument(string Path, string Title, nint Identity)
{
    internal static UiDocument Of(ModelDoc2 doc)
    {
        // Compare the controlling IUnknown within this attached STA and job. No COM
        // reference is kept by the snapshot, so the user can still close the document.
        var identity = Marshal.GetIUnknownForObject(doc);
        try { return new(doc.GetPathName(), doc.GetTitle(), identity); }
        finally { Marshal.Release(identity); }
    }

    internal static UiDocument? Active(ISldWorks app)
    {
        var active = app.ActiveDoc;
        try { return active is ModelDoc2 model ? Of(model) : null; }
        finally { ComObjects.Release(active); }
    }
}

internal sealed record UiPick(int Type, int Mark, byte[] Entity, byte[]? Component, byte[]? DrawingView)
{
    internal bool Matches(UiPick other, ModelDocExtension extension) =>
        Type == other.Type && Mark == other.Mark &&
        Same(Entity, other.Entity, extension) && Same(Component, other.Component, extension) &&
        Same(DrawingView, other.DrawingView, extension);

    private static bool Same(byte[]? left, byte[]? right, ModelDocExtension extension) =>
        left is null || right is null ? left is null && right is null :
        extension.IsSamePersistentID(left, right) == (int)swObjectEquality.swObjectSame;
}

/// <summary>Ordered, document-scoped selection. Capture does not activate the document or select anything.</summary>
internal sealed record UiSelection(UiDocument Document, IReadOnlyList<UiPick> Picks)
{
    internal static UiSelection Capture(ModelDoc2 doc)
    {
        var document = UiDocument.Of(doc);
        var manager = doc.SelectionManager;
        ModelDocExtension? extension = null;
        try
        {
            if (manager is not SelectionMgr selection)
                throw new InvalidOperationException($"Selection manager unavailable for {document.Title}.");

            extension = doc.Extension;
            var first = Read(doc, selection, extension);
            var second = Read(doc, selection, extension);
            if (!MatchPicks(first, second, extension))
                throw new InvalidOperationException($"Selection changed while reading {document.Title}.");
            return new(document, second);
        }
        finally
        {
            ComObjects.Release(extension);
            ComObjects.Release(manager);
        }
    }

    internal bool Matches(UiSelection other, ModelDoc2 doc)
    {
        if (Document != other.Document || Document != UiDocument.Of(doc))
            return false;
        var extension = doc.Extension;
        try { return MatchPicks(Picks, other.Picks, extension); }
        finally { ComObjects.Release(extension); }
    }

    private static bool MatchPicks(IReadOnlyList<UiPick> first, IReadOnlyList<UiPick> second,
        ModelDocExtension extension)
    {
        if (first.Count != second.Count)
            return false;
        for (var i = 0; i < first.Count; i++)
            if (!first[i].Matches(second[i], extension))
                return false;
        return true;
    }

    private static UiPick[] Read(ModelDoc2 doc, SelectionMgr selection, ModelDocExtension extension)
    {
        var count = selection.GetSelectedObjectCount2(-1);
        if (count < 0)
            throw new InvalidOperationException($"Selection count unavailable for {doc.GetTitle()}.");
        var picks = new UiPick[count];
        for (var index = 1; index <= count; index++)
        {
            var entity = selection.GetSelectedObject6(index, -1);
            object? component = null, view = null;
            try
            {
                if (doc is AssemblyDoc or DrawingDoc)
                    component = selection.GetSelectedObjectsComponent4(index, -1);
                if (doc is DrawingDoc)
                    view = selection.GetSelectedObjectsDrawingView2(index, -1);
                var type = selection.GetSelectedObjectType3(index, -1);
                var mark = selection.GetSelectedObjectMark(index);
                if (entity is null || type <= 0 || mark < 0)
                    throw new InvalidOperationException($"Selection {index} cannot be identified in {doc.GetTitle()}.");
                picks[index - 1] = new(type, mark, Reference(entity, extension, doc, index),
                    component is null ? null : Reference(component, extension, doc, index),
                    view is null ? null : Reference(view, extension, doc, index));
            }
            finally
            {
                ComObjects.Release(view);
                ComObjects.Release(component);
                ComObjects.Release(entity);
            }
        }
        return picks;
    }

    private static byte[] Reference(object entity, ModelDocExtension extension, ModelDoc2 doc, int index) =>
        extension.GetPersistReference3(entity) is byte[] { Length: > 0 } identity ? identity :
        throw new InvalidOperationException($"Selection {index} has no persistent identity in {doc.GetTitle()}.");
}

internal enum UiDisposition
{
    Unchanged,
    RestoreWorkerState,
    UserTookOver,
    KeepShownWindow,
    Ambiguous,
}

internal enum UiEvidence
{
    Unattributed,
    UninterruptedWorkerAction,
    PositiveUserAction,
}

/// <summary>Matching the installed state is necessary but insufficient evidence to overwrite it.</summary>
internal static class UiOwnership
{
    internal static UiDisposition DecideActivation(UiDocument? baseline, UiDocument? installed,
        UiDocument? current, UiEvidence evidence, bool shownForUser = false)
    {
        if (baseline is null && installed is not null && current == installed &&
            evidence == UiEvidence.UninterruptedWorkerAction && shownForUser)
            return UiDisposition.KeepShownWindow;
        return Decide(baseline == current, installed is not null && installed == current, evidence);
    }

    internal static UiDisposition Decide(bool matchesBaseline, bool matchesInstalled, UiEvidence evidence)
    {
        if (evidence == UiEvidence.PositiveUserAction)
            return UiDisposition.UserTookOver;
        if (matchesBaseline)
            return UiDisposition.Unchanged;
        return matchesInstalled && evidence == UiEvidence.UninterruptedWorkerAction
            ? UiDisposition.RestoreWorkerState
            : UiDisposition.Ambiguous;
    }
}
