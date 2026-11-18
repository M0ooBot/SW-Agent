using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>Reads what the <c>status</c> message carries (SPEC/01 §5.1): a few cheap calls. STA thread only.</summary>
internal static class StatusReader
{
    /// <summary>The open-document count and the active document.</summary>
    /// <param name="app">The attached SolidWorks.</param>
    /// <param name="time">The clock, for <c>asOf</c>.</param>
    /// <returns>The status message.</returns>
    public static StatusMessage Read(ISldWorks app, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(time);
        var count = app.GetDocumentCount();
        ActiveDocumentInfo? active = null;
        var doc = app.ActiveDoc;
        try
        {
            if (doc is ModelDoc2 model)
            {
                var type = DocTypes.FromSolidWorks(model.GetType());
                active = new ActiveDocumentInfo(model.GetPathName() ?? string.Empty, ReadTools.KindOf(type), KitReader.ActiveConfigurationOf(model, type));
            }
        }
        finally
        {
            ComObjects.Release(doc);
        }
        return new StatusMessage(Math.Max(count, active is null ? 0 : 1), time.GetUtcNow(), active);
    }
}
