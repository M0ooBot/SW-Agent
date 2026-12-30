using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Internal;

namespace SwAgent.Host.Documents;

internal sealed record UiPick(int Type, int Mark, byte[] Entity)
{
    internal bool Matches(UiPick other, ModelDocExtension extension) =>
        Type == other.Type && Mark == other.Mark &&
        extension.IsSamePersistentID(Entity, other.Entity) == (int)swObjectEquality.swObjectSame;
}

/// <summary>Ordered, document-scoped selection. Capture does not activate the document or select anything.</summary>
internal sealed record UiSelection(UiDocument Document, IReadOnlyList<UiPick> Picks)
{
    internal static UiSelection Capture(UiDocumentScope scope, ModelDoc2 doc)
    {
        var document = scope.Identify(doc);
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

    /// <summary>
    /// The same document with the same picks, value by value, without asking SolidWorks. The records' own equality compares the pick
    /// lists by reference, so it never matches. A false result is not proof of a change: two different persistent references can name
    /// one entity, which <see cref="Matches"/> asks SolidWorks about.
    /// </summary>
    internal bool SameAs(UiSelection other)
    {
        if (Document != other.Document || Picks.Count != other.Picks.Count)
            return false;
        for (var i = 0; i < Picks.Count; i++)
            if (Picks[i].Type != other.Picks[i].Type || Picks[i].Mark != other.Picks[i].Mark ||
                !Picks[i].Entity.AsSpan().SequenceEqual(other.Picks[i].Entity))
                return false;
        return true;
    }

    internal bool Matches(UiDocumentScope scope, UiSelection other, ModelDoc2 doc)
    {
        if (Document != other.Document || Document != scope.Identify(doc))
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
        if (count != 0 && doc is not (PartDoc or AssemblyDoc))
            throw new InvalidOperationException($"The selection context in {doc.GetTitle()} is unsupported.");
        var picks = new UiPick[count];
        for (var index = 1; index <= count; index++)
        {
            var entity = selection.GetSelectedObject6(index, -1);
            try
            {
                var type = selection.GetSelectedObjectType3(index, -1);
                var mark = selection.GetSelectedObjectMark(index);
                if (entity is null || type <= 0 || mark < 0)
                    throw new InvalidOperationException($"Selection {index} cannot be identified in {doc.GetTitle()}.");
                picks[index - 1] = new(type, mark, Reference(entity, extension, doc, index));
            }
            finally
            {
                ComObjects.Release(entity);
            }
        }
        return picks;
    }

    internal static byte[] Reference(object entity, ModelDocExtension extension, ModelDoc2 doc, int index) =>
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
