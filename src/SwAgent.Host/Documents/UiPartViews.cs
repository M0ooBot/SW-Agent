using SolidWorks.Interop.sldworks;
using SwAgent.Internal;

namespace SwAgent.Host.Documents;

/// <summary>Window identity for only the parts affected by a temporary UI action.</summary>
internal sealed record UiPartViews(long Target, long Previous)
{
    internal static UiPartViews? Capture(ISldWorks app, UiDocumentScope scope,
        UiDocument target, UiDocument previous)
    {
        var open = ComObjects.AsArray(app.GetDocuments());
        try
        {
            var targetHandle = 0L;
            var previousHandle = 0L;
            foreach (var item in open)
            {
                if (item is not ModelDoc2 model)
                    return null;
                var identity = scope.Identify(model);
                if (identity == target)
                    targetHandle = SingleView(model);
                else if (identity == previous)
                    previousHandle = SingleView(model);
            }
            if (target == previous)
                return targetHandle == 0 ? null : new(targetHandle, targetHandle);
            return targetHandle == 0 || previousHandle == 0 || targetHandle == previousHandle
                ? null : new(targetHandle, previousHandle);
        }
        finally
        {
            foreach (var item in open)
                ComObjects.Release(item);
        }
    }

    private static long SingleView(ModelDoc2 model)
    {
        var extension = model.Extension;
        try
        {
            if (!model.Visible || extension.GetModelViewCount() != 1)
                return 0;
            var view = model.IActiveView;
            try
            {
                var handle = view?.GetViewHWndx64() ?? 0;
                return extension.GetModelViewCount() == 1 ? handle : 0;
            }
            finally { ComObjects.Release(view); }
        }
        finally { ComObjects.Release(extension); }
    }
}
