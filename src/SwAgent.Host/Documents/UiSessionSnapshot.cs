using SolidWorks.Interop.sldworks;
using SwAgent.Host.Journal;
using SwAgent.Internal;

namespace SwAgent.Host.Documents;

internal sealed record UiDocumentState(UiSelection Selection, bool Visible);

/// <summary>A passive inventory and ordered selection baseline for a full-API job.</summary>
internal sealed record UiSessionSnapshot(UiDocument? Active, IReadOnlyList<UiDocumentState> Documents)
{
    internal static UiSessionSnapshot Capture(ISldWorks app, UiDocumentScope scope)
    {
        var before = scope.Active(app);
        var open = ComObjects.AsArray(app.GetDocuments());
        try
        {
            var documents = new List<UiDocumentState>(open.Length);
            foreach (var item in open)
            {
                JobCommandScope.Between();
                if (item is not ModelDoc2 doc)
                    throw new InvalidOperationException("The worker could not inspect an open document.");
                documents.Add(new(UiSelection.Capture(scope, doc), doc.Visible));
            }

            // GetDocuments is an inventory, not a transaction. Refuse a baseline that raced a
            // detectable window switch, open or close while the selection lists were read.
            var latest = ComObjects.AsArray(app.GetDocuments());
            try
            {
                var remaining = documents.Select(state => state.Selection.Document).ToHashSet();
                if (latest.Length != open.Length ||
                    latest.Any(item => item is not ModelDoc2 doc || !remaining.Remove(scope.Identify(doc))) ||
                    before != scope.Active(app))
                    throw new InvalidOperationException("SolidWorks changed its open documents or active window while establishing the UI baseline.");
            }
            finally
            {
                foreach (var item in latest)
                    ComObjects.Release(item);
            }
            return new(before, documents);
        }
        finally
        {
            foreach (var item in open)
                ComObjects.Release(item);
        }
    }
}
