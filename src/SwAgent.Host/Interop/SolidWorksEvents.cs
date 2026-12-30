using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using SolidWorks.Interop.sldworks;
using SwAgent.Host.Connection;

namespace SwAgent.Host.Interop;

/// <summary>
/// The worker's SolidWorks event subscriptions: at most one connection-point <c>Advise</c> per event source (the
/// application or one document) and event interface, however many handlers and subscribers there are.
/// </summary>
/// <remarks>
/// <para>#51 (docs/spikes/51-assembly-event-crash.md): <c>IConnectionPointContainer.FindConnectionPoint</c> for an event
/// interface a document does not source (<c>DPartDocEvents</c> on an assembly or a drawing, <c>DAssemblyDocEvents</c> on
/// a drawing) faults inside SolidWorks (c0000005 at address 0, the call failing with RPC_E_SERVERFAULT) and holds it for
/// 6.6-15.6 s, the first time in a session; the lookup of the interface the document does source is safe. .NET makes
/// that lookup for every type test or cast of a COM object to an interop <c>_Event</c> interface
/// (<c>model is DPartDocEvents_Event</c>), which is how the old observer reached it. So documents are classified by
/// their document interfaces (<see cref="DocumentInterface"/>, plain QueryInterface) and this class asks only for the
/// interface the caller names for that document. Product code never names an <c>_Event</c> interface
/// (src/BannedSymbols.txt and SolidWorksEventsTests); each <c>+=</c> on one would also cost one more <c>Advise</c>.</para>
/// <para>Every subscriber goes through <see cref="Subscribe"/>, which multiplexes all of them over one
/// <see cref="SolidWorksEventSink"/> per source and interface and calls <c>Unadvise</c> when the last one leaves. The
/// registry is keyed by the runtime-callable wrapper: after <c>ReleaseFinal</c> of a document's wrapper a new wrapper is
/// a new key, so release wrappers only after their subscriptions are disposed, or a second <c>Advise</c> follows.
/// Subscribe and dispose on the worker's STA thread (checked): the connection points are STA objects. A closed
/// document's connection stays registered until its subscribers dispose (they own its lifetime, and DestroyNotify2 is
/// theirs to act on); <c>Unadvise</c> on a closed document can fail, and that failure is thrown to the disposer.</para>
/// <para>Callbacks arrive on COM RPC threads (the sink is agile, as the interop's own sink helpers are), possibly
/// while the STA is inside a SolidWorks call. Handlers must be thread-safe, must not call SolidWorks, must not keep
/// a COM-object argument (it is released when the handlers return) and must never take the registry's lock (no
/// <see cref="Subscribe"/> or dispose from a callback). A handler returns the event's answer: 0 for a post-notify;
/// for a pre-notify, the first non-zero answer of all handlers is what SolidWorks receives, whatever the others do.
/// Events with by-reference parameters cannot be subscribed. A handler that throws, or arguments that cannot be
/// decoded, are reported to the subscription's failure callback (coverage lost); SolidWorks always gets S_OK.
/// A subscriber that needs its callback on the STA (AssemblyRebuildSubscription) keeps its own STA-marshaled sink.</para>
/// <para>A managed event source (a test double that implements the interop's <c>_Event</c> interface but not
/// <see cref="IConnectionPointContainer"/>) is bound through its .NET events instead; no COM is involved.</para>
/// </remarks>
internal static class SolidWorksEvents
{
    private static readonly object Gate = new();
    private static readonly Dictionary<Key, Connection> Connections = [];

    /// <summary>SolidWorks 2024.</summary>
    private const int CrashingMajor = 32;

    /// <summary>
    /// Whether an application event sink may be advised on this SolidWorks: the one place that decides it. On SolidWorks 2024
    /// (revision 32) an advised application sink can crash SolidWorks when a drawing and its assembly are closed, whether or not
    /// its event ever fires (docs/spikes/14-sw2024-mate-close-crash.md). A revision that cannot be read counts as 2024. Where it is
    /// refused, the session is sampled instead (<see cref="Documents.ActiveDocumentSampler"/>, and the open documents at each
    /// comparison).
    /// </summary>
    internal static bool ApplicationSinkAllowed(ISldWorks app)
    {
        string? revision = null;
        try { revision = app.RevisionNumber(); }
#pragma warning disable CA1031 // Whatever keeps the revision from being read, the safe answer is the same.
        catch (Exception error) when (!ComErrors.IsDisconnect(error)) { }
#pragma warning restore CA1031
        return InstanceRanking.ParseRevision(revision) is [var major, ..] && major != CrashingMajor;
    }

    /// <summary>The document event interface of a part, assembly or drawing, or null for anything else. Asks for the
    /// document interfaces (plain QueryInterface), never for the <c>_Event</c> interfaces (FindConnectionPoint).</summary>
    internal static Type? DocumentInterface(object model) => model switch
    {
        IPartDoc => typeof(DPartDocEvents),
        IAssemblyDoc => typeof(DAssemblyDocEvents),
        IDrawingDoc => typeof(DDrawingDocEvents),
        _ => null,
    };

    /// <summary>
    /// Subscribes <paramref name="handlers"/> (event method names of <paramref name="dispinterface"/>, such as
    /// <c>ModifyNotify</c>, with delegates of the same signature) to <paramref name="source"/>. Every handler is
    /// checked against the event's signature before anything is subscribed. <paramref name="failed"/> hears of a handler
    /// that threw and of events whose arguments could not be decoded (it runs on an RPC thread and must not throw).
    /// Dispose the result to unsubscribe.
    /// </summary>
    internal static IDisposable Subscribe(object source, Type dispinterface, IReadOnlyList<(string Event, Delegate Handler)> handlers,
        Action<Exception>? failed = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(dispinterface);
        ArgumentNullException.ThrowIfNull(handlers);
        if (dispinterface == typeof(DSldWorksEvents) && source is ISldWorks app && !ApplicationSinkAllowed(app))
            throw new InvalidOperationException("No application event sink is advised on this SolidWorks (spike 14).");
        var bindings = handlers.Select(entry => SolidWorksEventBinding.Create(dispinterface, entry.Event, entry.Handler, failed)).ToArray();
        if (bindings.Length == 0)
            throw new ArgumentException("No event handlers to subscribe.", nameof(handlers));
        if (source is not IConnectionPointContainer container)
        {
            if (Marshal.IsComObject(source))
                throw new InvalidOperationException($"The SolidWorks object exposes no connection points for {dispinterface.Name}.");
            return ManagedEvents.Subscribe(source, dispinterface, bindings);
        }

        RequireSta();
        var key = new Key(source, dispinterface.GUID);
        lock (Gate)
        {
            if (!Connections.TryGetValue(key, out var connection))
            {
                var opened = Connection.Open(container, dispinterface);
                // Advise is a COM call: the STA may have dispatched a reentrant Subscribe for the same source meanwhile.
                if (Connections.TryGetValue(key, out connection))
                    opened.Close();
                else
                    Connections.Add(key, connection = opened);
            }
            connection.Sink.Add(bindings);
            return new Subscription(key, bindings);
        }
    }

    private static void Unsubscribe(Key key, SolidWorksEventBinding[] bindings)
    {
        RequireSta();
        lock (Gate)
        {
            foreach (var binding in bindings)
                binding.Deactivate();
            if (!Connections.TryGetValue(key, out var connection) || connection.Sink.Remove(bindings) > 0)
                return;
            Connections.Remove(key);
            connection.Close();
        }
    }

    private static void RequireSta()
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new InvalidOperationException("SolidWorks events are subscribed and released on the worker's STA thread.");
    }

    /// <summary>Reference identity of the source (one runtime-callable wrapper per COM object on the STA) and the
    /// interface.</summary>
    private readonly struct Key(object source, Guid dispinterface) : IEquatable<Key>
    {
        private readonly object _source = source;
        private readonly Guid _interface = dispinterface;

        public bool Equals(Key other) => ReferenceEquals(_source, other._source) && _interface == other._interface;
        public override bool Equals(object? obj) => obj is Key other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(RuntimeHelpers.GetHashCode(_source), _interface);
    }

    private sealed class Connection(IConnectionPoint point, int cookie, SolidWorksEventSink sink)
    {
        internal SolidWorksEventSink Sink { get; } = sink;

        internal static Connection Open(IConnectionPointContainer container, Type dispinterface)
        {
            var iid = dispinterface.GUID;
            container.FindConnectionPoint(ref iid, out var point);
            if (point is null)
                throw new InvalidOperationException($"SolidWorks exposes no {dispinterface.Name} connection point.");
            var sink = new SolidWorksEventSink(iid);
            try
            {
                point.Advise(sink, out var cookie);
                return new(point, cookie, sink);
            }
            catch
            {
                sink.Deactivate();
                Release(point);
                throw;
            }
        }

        internal void Close()
        {
            Sink.Deactivate();
            try { point.Unadvise(cookie); }
            finally { Release(point); }
        }

        private static void Release(IConnectionPoint point)
        {
            if (Marshal.IsComObject(point))
                Marshal.ReleaseComObject(point);
        }
    }

    private sealed class Subscription(Key key, SolidWorksEventBinding[] bindings) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            RequireSta(); // before the subscription counts as disposed, so a refused dispose can be repeated on the STA
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                Unsubscribe(key, bindings);
        }
    }

    /// <summary>A managed source: its <c>_Event</c> interface's .NET events, one per handler.</summary>
    private static class ManagedEvents
    {
        internal static IDisposable Subscribe(object source, Type dispinterface, SolidWorksEventBinding[] bindings)
        {
            var events = dispinterface.Assembly.GetType(dispinterface.FullName + "_Event");
            if (events is null || !events.IsInstanceOfType(source))
                throw new InvalidOperationException($"The event source raises no {dispinterface.Name} events.");
            var added = new List<(EventInfo Event, Delegate Handler)>();
            try
            {
                foreach (var binding in bindings)
                {
                    var info = events.GetEvent(binding.Event)
                        ?? throw new InvalidOperationException($"{events.Name} has no event {binding.Event}.");
                    var handler = Delegate.CreateDelegate(info.EventHandlerType!, binding.Handler, "Invoke");
                    info.AddEventHandler(source, handler);
                    added.Add((info, handler));
                }
            }
            catch
            {
                Remove(source, added);
                throw;
            }
            return new Detach(() => Remove(source, added));
        }

        private static void Remove(object source, List<(EventInfo Event, Delegate Handler)> added)
        {
            for (var index = added.Count - 1; index >= 0; index--)
                added[index].Event.RemoveEventHandler(source, added[index].Handler);
            added.Clear();
        }

        private sealed class Detach(Action detach) : IDisposable
        {
            private Action? _detach = detach;

            public void Dispose() => Interlocked.Exchange(ref _detach, null)?.Invoke();
        }
    }
}

/// <summary>One handler of one event, checked against the event's signature in the interop's dispinterface.</summary>
internal sealed class SolidWorksEventBinding
{
    private readonly Type[] _parameters;
    private volatile bool _active = true;

    private SolidWorksEventBinding(string name, int dispId, Delegate handler, Type[] parameters, Action<Exception>? failed)
    {
        Event = name;
        DispId = dispId;
        Handler = handler;
        Failed = failed;
        _parameters = parameters;
    }

    internal string Event { get; }
    internal int DispId { get; }
    internal Delegate Handler { get; }
    internal Action<Exception>? Failed { get; }
    internal bool Active => _active;

    internal static SolidWorksEventBinding Create(Type dispinterface, string name, Delegate handler, Action<Exception>? failed = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var method = dispinterface.GetMethod(name)
            ?? throw new ArgumentException($"{dispinterface.Name} has no event {name}.", nameof(name));
        var dispId = method.GetCustomAttribute<DispIdAttribute>()?.Value
            ?? throw new ArgumentException($"{dispinterface.Name}.{name} has no DISPID.", nameof(name));
        var expected = method.GetParameters();
        var invoke = handler.GetType().GetMethod("Invoke")!;
        var actual = invoke.GetParameters();
        if (invoke.ReturnType != method.ReturnType || actual.Length != expected.Length ||
            expected.Where((parameter, index) => parameter.ParameterType.IsByRef || actual[index].ParameterType.IsByRef ||
                !actual[index].ParameterType.IsAssignableFrom(parameter.ParameterType)).Any())
        {
            throw new ArgumentException($"The handler for {dispinterface.Name}.{name} must take " +
                $"({string.Join(", ", expected.Select(parameter => parameter.ParameterType.Name))}) and return {method.ReturnType.Name}.", nameof(handler));
        }
        return new(name, dispId, handler, [.. actual.Select(parameter => parameter.ParameterType)], failed);
    }

    internal void Deactivate() => _active = false;

    /// <summary>Calls the handler with SolidWorks' arguments, converted to its parameter types where they differ
    /// (a VT_I2 for an int, say), and returns its answer.</summary>
    internal int Invoke(object?[] arguments)
    {
        if (arguments.Length != _parameters.Length)
            throw new TargetParameterCountException($"{Event} arrived with {arguments.Length} arguments, not {_parameters.Length}.");
        var converted = new object?[arguments.Length];
        for (var index = 0; index < arguments.Length; index++)
            converted[index] = Convert(arguments[index], _parameters[index]);
        try
        {
            return Handler.DynamicInvoke(converted) is { } answer ? System.Convert.ToInt32(answer, CultureInfo.InvariantCulture) : 0;
        }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }

    private static object? Convert(object? value, Type type)
    {
        if (value is null || type.IsInstanceOfType(value))
            return value;
        if (value is DBNull or Missing)
            return null;
        return value is IConvertible && (type.IsPrimitive || type == typeof(string) || type == typeof(decimal))
            ? System.Convert.ChangeType(value, type, CultureInfo.InvariantCulture)
            : throw new InvalidCastException($"A SolidWorks event argument of type {value.GetType().Name} cannot be passed as {type.Name}.");
    }
}

/// <summary>IDispatch as a plain vtable, so one managed sink answers any SolidWorks event dispinterface by DISPID.</summary>
[ComImport]
[Guid("00020400-0000-0000-C000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IEventDispatch
{
    /// <summary>IDispatch::GetTypeInfoCount: the sink offers no type information.</summary>
    [PreserveSig]
    int GetTypeInfoCount(out uint count);

    /// <summary>IDispatch::GetTypeInfo.</summary>
    [PreserveSig]
    int GetTypeInfo(uint index, uint locale, out nint typeInfo);

    /// <summary>IDispatch::GetIDsOfNames: SolidWorks raises events by DISPID only.</summary>
    [PreserveSig]
    int GetIDsOfNames(ref Guid riid, nint names, uint count, uint locale, nint dispIds);

    /// <summary>IDispatch::Invoke: one SolidWorks event.</summary>
    [PreserveSig]
    int Invoke(int dispId, ref Guid riid, uint locale, ushort flags, nint parameters, nint result, nint exception, nint argumentError);
}

/// <summary>
/// The one connection-point sink of an event source and interface (<see cref="SolidWorksEvents"/>): answers
/// QueryInterface for the event interface and IDispatch, and fans each event out to the handlers subscribed to its
/// DISPID. Agile: COM calls it on RPC threads, never marshaled to the STA.
/// </summary>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class SolidWorksEventSink : IEventDispatch, ICustomQueryInterface
{
    private const int SOk = 0;
    private const int ENotImpl = unchecked((int)0x80004001);
    private static readonly Guid DispatchIid = typeof(IEventDispatch).GUID;
    private static readonly int VariantSize = Marshal.SizeOf<VariantLayout>();
    private readonly Guid _interface;
    private readonly object _gate = new();
    private Dictionary<int, SolidWorksEventBinding[]> _handlers = [];
    private volatile bool _active = true;

    internal SolidWorksEventSink(Guid eventInterface) => _interface = eventInterface;

    /// <summary>The DISPIDs with at least one handler.</summary>
    internal int[] DispIds { get { lock (_gate) return [.. _handlers.Keys.Order()]; } }

    internal void Add(SolidWorksEventBinding[] bindings)
    {
        lock (_gate)
        {
            var next = new Dictionary<int, SolidWorksEventBinding[]>(_handlers);
            foreach (var binding in bindings)
                next[binding.DispId] = next.TryGetValue(binding.DispId, out var list) ? [.. list, binding] : [binding];
            Volatile.Write(ref _handlers, next);
        }
    }

    /// <summary>Removes the bindings and returns how many handlers remain.</summary>
    internal int Remove(SolidWorksEventBinding[] bindings)
    {
        lock (_gate)
        {
            var next = new Dictionary<int, SolidWorksEventBinding[]>(_handlers);
            foreach (var binding in bindings)
            {
                if (!next.TryGetValue(binding.DispId, out var list))
                    continue;
                SolidWorksEventBinding[] rest = [.. list.Where(item => !ReferenceEquals(item, binding))];
                if (rest.Length == 0) next.Remove(binding.DispId);
                else next[binding.DispId] = rest;
            }
            Volatile.Write(ref _handlers, next);
            return next.Values.Sum(list => list.Length);
        }
    }

    internal void Deactivate() => _active = false;

    CustomQueryInterfaceResult ICustomQueryInterface.GetInterface(ref Guid iid, out nint ppv)
    {
        ppv = 0;
        if (iid != _interface && iid != DispatchIid)
            return CustomQueryInterfaceResult.NotHandled;
        ppv = Marshal.GetComInterfaceForObject(this, typeof(IEventDispatch), CustomQueryInterfaceMode.Ignore);
        return CustomQueryInterfaceResult.Handled;
    }

    /// <inheritdoc/>
    public int GetTypeInfoCount(out uint count)
    {
        count = 0;
        return SOk;
    }

    /// <inheritdoc/>
    public int GetTypeInfo(uint index, uint locale, out nint typeInfo)
    {
        typeInfo = 0;
        return ENotImpl;
    }

    /// <inheritdoc/>
    public int GetIDsOfNames(ref Guid riid, nint names, uint count, uint locale, nint dispIds) => ENotImpl;

    /// <inheritdoc/>
    public int Invoke(int dispId, ref Guid riid, uint locale, ushort flags, nint parameters, nint result, nint exception, nint argumentError)
    {
        if (!_active || !Volatile.Read(ref _handlers).TryGetValue(dispId, out var bindings))
            return SOk; // an event no one subscribed to
        var answer = 0;
        object?[] arguments = [];
#pragma warning disable CA1031 // Failures go to the subscribers' failure callbacks, never through COM: SolidWorks gets S_OK.
        try
        {
            arguments = Decode(parameters);
        }
        catch (Exception error)
        {
            // No handler can run, so every subscriber of this event has lost coverage.
            foreach (var failed in bindings.Where(binding => binding.Active).Select(binding => binding.Failed).OfType<Action<Exception>>().Distinct())
                Report(failed, error);
            Answer(result, 0);
            return SOk;
        }
        try
        {
            foreach (var binding in bindings)
            {
                if (!binding.Active)
                    continue;
                try
                {
                    var value = binding.Invoke(arguments);
                    if (answer == 0)
                        answer = value;
                }
                catch (Exception error)
                {
                    if (binding.Failed is { } failed)
                        Report(failed, error);
                }
            }
        }
        finally
        {
            // A COM object SolidWorks passed (DimensionChangeNotify's display dimension) is not kept by any handler.
            foreach (var argument in arguments)
            {
                if (argument is not null && Marshal.IsComObject(argument))
                    Marshal.ReleaseComObject(argument);
            }
        }
        Answer(result, answer);
        return SOk;

        static void Report(Action<Exception> failed, Exception error)
        {
            try { failed(error); }
            catch (Exception) { } // a failure callback must not throw; nothing else can be told
        }
#pragma warning restore CA1031
    }

    private static void Answer(nint result, int answer)
    {
        if (result != 0)
            Marshal.GetNativeVariantForObject(answer, result);
    }

    /// <summary>The arguments in declared order. rgvarg holds named arguments first (their positions in
    /// rgdispidNamedArgs), then the positional ones last to first.</summary>
    private static object?[] Decode(nint parameters)
    {
        var dispatch = parameters == 0 ? default : Marshal.PtrToStructure<DISPPARAMS>(parameters);
        var arguments = new object?[dispatch.cArgs];
        var positional = dispatch.cArgs - dispatch.cNamedArgs;
        for (var index = 0; index < dispatch.cArgs; index++)
        {
            var position = index < dispatch.cNamedArgs
                ? Marshal.ReadInt32(dispatch.rgdispidNamedArgs, index * sizeof(int))
                : positional - 1 - (index - dispatch.cNamedArgs);
            if (position < 0 || position >= arguments.Length)
                throw new ArgumentException($"A SolidWorks event argument names position {position} of {arguments.Length}.");
            arguments[position] = Marshal.GetObjectForNativeVariant(dispatch.rgvarg + index * VariantSize);
        }
        return arguments;
    }

    /// <summary>The size of a VARIANT on this platform (24 bytes on x64).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct VariantLayout
    {
        public ushort Type;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public nint Value;
        public nint Record;
    }
}
