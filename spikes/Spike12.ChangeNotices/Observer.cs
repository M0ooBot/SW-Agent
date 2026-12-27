using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using SolidWorks.Interop.sldworks;
using SwAgent.Host.Documents;
using SwAgent.Host.Interop;
using SwAgent.Host.Verification;

namespace SwAgent.Spikes.Spike12;

/// <summary>One notice as it arrived: <see cref="Stopwatch.GetTimestamp"/> ticks, which every process on the PC shares.</summary>
public sealed record Notice(long At, string Document, string Event, bool OnSta);

/// <summary>
/// One open document as the check reads it: the cheap values, and what <c>ClosedStepAct.CaptureSession</c> compares (content,
/// visibility, selection). A read that failed is recorded in place of its value.
/// </summary>
internal sealed record DocRead(string Name, string Path, nint Identity, int Stamp, bool Dirty, string? Configuration, bool Visible, int Features,
    ReadModelContent? Content, UiSelection? Selection, string? Error);

/// <summary>
/// The side that would be SW-Agent's worker: subscribes to every event of every open document through the product's sink, and
/// reads documents as the worker does. Everything here runs on the session's STA; the handlers run on COM RPC threads.
/// </summary>
internal sealed class Observer : IDisposable
{
    private readonly List<IDisposable> _subscriptions = [];
    private readonly List<ModelDoc2> _held = [];
    private readonly ConcurrentQueue<Notice> _notices = new();
    private readonly int _sta = System.Environment.CurrentManagedThreadId;

    public List<string> Failures { get; } = [];

    public Notice[] Notices => [.. _notices];

    /// <summary>Every event of a dispinterface by DISPID.</summary>
    public static Dictionary<int, string> Events(Type dispinterface) => dispinterface.GetMethods()
        .Select(m => (Id: m.GetCustomAttribute<DispIdAttribute>()?.Value, m.Name))
        .Where(m => m.Id is not null)
        .GroupBy(m => m.Id!.Value).ToDictionary(g => g.Key, g => g.First().Name);

    /// <summary>The events the worker's sink (SolidWorksEvents) refuses today: those with a by-reference parameter.</summary>
    public static string[] ByReference(Type dispinterface) => dispinterface.GetMethods()
        .Where(m => m.GetParameters().Any(p => p.ParameterType.IsByRef)).Select(m => m.Name).ToArray();

    /// <summary>One connection-point Advise of a sink that records every event's name. Call on the STA.</summary>
    public static IDisposable Subscribe(object source, Type dispinterface, Action<string> record)
    {
        var container = (IConnectionPointContainer)source;
        var iid = dispinterface.GUID;
        container.FindConnectionPoint(ref iid, out var point);
        var sink = new NameSink(iid, Events(dispinterface), record);
        point!.Advise(sink, out var cookie);
        return new Unadvise(point, cookie);
    }

    private sealed class Unadvise(IConnectionPoint point, int cookie) : IDisposable
    {
        public void Dispose()
        {
            try { point.Unadvise(cookie); }
            finally { Marshal.ReleaseComObject(point); }
        }
    }

    private void Record(string document, string name) =>
        _notices.Enqueue(new(Stopwatch.GetTimestamp(), document, name, System.Environment.CurrentManagedThreadId == _sta));

    /// <summary>Subscribes the application (rows named <c>(app)</c>) and every open document, named by its file name.</summary>
    public void Watch(ISldWorks app, bool application = true)
    {
        // SPIKE12_NO_APP_SINK=1: document sinks only (SolidWorks 2024 has crashed with an application sink from outside it).
        if (application && System.Environment.GetEnvironmentVariable("SPIKE12_NO_APP_SINK") != "1")
            _subscriptions.Add(Subscribe(app, typeof(DSldWorksEvents), name => Record("(app)", name)));
        foreach (var model in Documents(app))
        {
            var document = NameOf(model);
            _held.Add(model);
            try
            {
                var events = SolidWorksEvents.DocumentInterface(model) ?? throw new InvalidOperationException("No event interface.");
                _subscriptions.Add(Subscribe(model, events, name => Record(document, name)));
            }
            catch (Exception error) when (error is InvalidOperationException or COMException or ArgumentException)
            {
                Failures.Add(document + ": " + error.Message);
            }
        }
    }

    public static List<ModelDoc2> Documents(ISldWorks app) => (app.GetDocuments() as object[] ?? []).Cast<ModelDoc2>().ToList();

    /// <summary>The file name; <c>untitled</c> for a document never saved, <c>virtual</c> for a component kept inside its
    /// assembly (their titles differ from run to run).</summary>
    public static string NameOf(ModelDoc2 model) =>
        model.GetTitle().Contains('^', StringComparison.Ordinal) ? "virtual"
        : model.GetPathName() is { Length: > 0 } path ? System.IO.Path.GetFileNameWithoutExtension(path).ToLowerInvariant()
        : "untitled";

    private static nint IdentityOf(ModelDoc2 model)
    {
        var pointer = Marshal.GetIUnknownForObject(model);
        Marshal.Release(pointer);
        return pointer;
    }

    /// <summary>The cheap check of the proposal, plus the other values a check could re-read for little: nothing walks the model.</summary>
    public static List<DocRead> Cheap(ISldWorks app) => Documents(app).Select(model => new DocRead(NameOf(model), model.GetPathName(), IdentityOf(model),
        model.GetUpdateStamp(), model.GetSaveFlag(), (model.ConfigurationManager?.ActiveConfiguration as Configuration)?.Name,
        model.Visible, model.GetFeatureCount(), null, null, null)).ToList();

    /// <summary>What the product reads of every open document today.</summary>
    public static List<DocRead> Full(ISldWorks app)
    {
        // As CaptureSession does (#60): the reads are the same with the flag set, only faster.
        var inProgress = app.CommandInProgress;
        app.CommandInProgress = true;
        try { return ReadAll(app); }
        finally { app.CommandInProgress = inProgress; }
    }

    private static List<DocRead> ReadAll(ISldWorks app)
    {
        using var scope = new UiDocumentScope();
        var rows = new List<DocRead>();
        foreach (var model in Documents(app))
        {
            var errors = new List<string>();
            ReadModelState? state = null;
            UiSelection? selection = null;
            try { state = ReadModelState.Capture(model, full: true, CancellationToken.None); }
            catch (Exception error) { errors.Add("model: " + error.Message); }
            try { selection = UiSelection.Capture(scope, model); }
            catch (Exception error) { errors.Add("selection: " + error.Message); }
            rows.Add(new(NameOf(model), model.GetPathName(), IdentityOf(model), state?.Stamp ?? model.GetUpdateStamp(), state?.Dirty ?? model.GetSaveFlag(),
                state is null ? null : state.Configuration, model.Visible, model.GetFeatureCount(), state?.Content, selection,
                errors.Count == 0 ? null : string.Join("; ", errors)));
        }
        return rows;
    }

    public static string? Active(ISldWorks app) => app.ActiveDoc is ModelDoc2 model ? NameOf(model) : null;

    /// <summary>Releases every subscription; a closed document may refuse, which is recorded.</summary>
    public void Dispose()
    {
        for (var i = _subscriptions.Count - 1; i >= 0; i--)
        {
            try { _subscriptions[i].Dispose(); }
            catch (Exception error) { Failures.Add("unsubscribe: " + error.Message); }
        }
        _subscriptions.Clear();
        _held.Clear();
    }
}

/// <summary>
/// The product's sink without its argument decoding, so that events with by-reference parameters (SuppressionStateChangeNotify,
/// ComponentMoveNotify2, AddMatePostNotify2) arrive too: a notice only has to say which document raised what. Agile: COM
/// calls it on RPC threads.
/// </summary>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class NameSink : IEventDispatch, ICustomQueryInterface
{
    private readonly Guid _interface;
    private readonly IReadOnlyDictionary<int, string> _names;
    private readonly Action<string> _record;

    internal NameSink(Guid eventInterface, IReadOnlyDictionary<int, string> names, Action<string> record) =>
        (_interface, _names, _record) = (eventInterface, names, record);

    CustomQueryInterfaceResult ICustomQueryInterface.GetInterface(ref Guid iid, out nint ppv)
    {
        ppv = 0;
        if (iid != _interface && iid != typeof(IEventDispatch).GUID)
            return CustomQueryInterfaceResult.NotHandled;
        ppv = Marshal.GetComInterfaceForObject(this, typeof(IEventDispatch), CustomQueryInterfaceMode.Ignore);
        return CustomQueryInterfaceResult.Handled;
    }

    /// <inheritdoc/>
    public int GetTypeInfoCount(out uint count)
    {
        count = 0;
        return 0;
    }

    /// <inheritdoc/>
    public int GetTypeInfo(uint index, uint locale, out nint typeInfo)
    {
        typeInfo = 0;
        return unchecked((int)0x80004001);
    }

    /// <inheritdoc/>
    public int GetIDsOfNames(ref Guid riid, nint names, uint count, uint locale, nint dispIds) => unchecked((int)0x80004001);

    /// <inheritdoc/>
    public int Invoke(int dispId, ref Guid riid, uint locale, ushort flags, nint parameters, nint result, nint exception, nint argumentError)
    {
        _record(_names.TryGetValue(dispId, out var name) ? name : "dispid " + dispId);
        // S_OK and no result: every pre-notification goes ahead.
        return 0;
    }
}
