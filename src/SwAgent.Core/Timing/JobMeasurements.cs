using System.Diagnostics;

namespace SwAgent.Core.Timing;

/// <summary>
/// Where one job's time went: exclusive phase times and the self time of the SolidWorks and Kit members a compiled script
/// called (DESIGN.md §13.1). Ambient on the job's STA thread; every call is a no-op elsewhere. Names and numbers only.
/// </summary>
public sealed class JobMeasurements : IDisposable
{
    /// <summary>The most members a result names; the rest are summed under <see cref="OtherMembers"/>.</summary>
    public const int TopMembers = 10;

    /// <summary>The entry that sums the members outside the top list.</summary>
    public const string OtherMembers = "(other)";

    [ThreadStatic]
    private static JobMeasurements? _current;

    private readonly JobMeasurements? _previous = _current;
    private readonly Dictionary<string, long> _phases = new(StringComparer.Ordinal);
    private readonly List<string> _phaseOrder = [];
    private readonly Dictionary<string, (long Count, long Ticks)> _calls = new(StringComparer.Ordinal);
    private readonly Stack<(long Start, long Children)> _open = new();
    private readonly Stack<PhaseScope> _kit = new();
    private string? _region;
    private string? _phase;
    private string? _key;
    private long _since;

    /// <summary>The region from the Acting boundary to the script's first line.</summary>
    public const string BeforeSnippet = "beforeSnippet";

    /// <summary>The region of the script: what has no phase of its own there is the script's code and its SolidWorks calls.</summary>
    public const string InSnippet = "snippet";

    /// <summary>The region from the script's last line to the Verifying boundary.</summary>
    public const string AfterSnippet = "afterSnippet";

    private JobMeasurements() => _current = this;

    /// <summary>Starts collecting on this thread; dispose to stop.</summary>
    public static JobMeasurements Start() => new();

    /// <summary>The write route this job ran, such as <c>agent-v1/LiveEdit</c>; null for a job that is not a write.</summary>
    public string? Route { get; private set; }

    /// <summary>Names the write route. The first name stays, so a route's own name wins over a fallback.</summary>
    /// <param name="route">The route.</param>
    public static void SetRoute(string route)
    {
        if (_current is { } current)
            current.Route ??= route;
    }

    /// <summary>How many documents were open when the job first listed them; null when it listed none.</summary>
    public int? OpenDocuments { get; private set; }

    /// <summary>Records how many documents are open, from a list the job reads anyway. The first count stays.</summary>
    /// <param name="count">The count.</param>
    public static void SetOpenDocuments(int count)
    {
        if (_current is { } current)
            current.OpenDocuments ??= count;
    }

    private readonly List<CaptureLine> _captures = [];

    /// <summary>One capture of the open documents' state: how long it took, how many documents it covered and how many were unsaved.</summary>
    public readonly record struct CaptureLine(long Ms, int Documents, int Dirty);

    /// <summary>The captures this job took, in order.</summary>
    public IReadOnlyList<CaptureLine> Captures => _captures;

    /// <summary>Records one capture of the open documents.</summary>
    /// <param name="milliseconds">How long it took.</param>
    /// <param name="documents">The documents it covered.</param>
    /// <param name="dirty">How many of them had unsaved changes.</param>
    public static void RecordCapture(double milliseconds, int documents, int dirty) =>
        _current?._captures.Add(new((long)milliseconds, documents, dirty));

    /// <summary>
    /// Enters a region of the write, or leaves it with null. A region's time is named after it, and a phase inside it
    /// <c>region/phase</c>, so a region's entries add up to the time spent in it.
    /// </summary>
    /// <param name="region">The region.</param>
    public static void Region(string? region)
    {
        if (_current is { } current)
            current.Switch(region, current._phase);
    }

    /// <summary>
    /// The script's own extent, in the region <see cref="InSnippet"/>. After it, a write that was in
    /// <see cref="BeforeSnippet"/> is in <see cref="AfterSnippet"/>.
    /// </summary>
    public static SnippetScope Snippet()
    {
        if (_current is not { } current)
            return default;
        var scope = new SnippetScope(current, current._region == BeforeSnippet ? AfterSnippet : current._region, current._phase);
        current.Switch(InSnippet, null);
        return scope;
    }

    /// <summary>
    /// Attributes the time until disposal to <paramref name="name"/>, taking it out of any enclosing phase, so phase times never
    /// overlap.
    /// </summary>
    /// <param name="name">The phase.</param>
    public static PhaseScope Phase(string name) => _current is { } current ? current.Enter(name) : default;

    /// <summary>Like <see cref="Phase"/>, but leaves the time to the enclosing phase when there is one.</summary>
    /// <param name="name">The phase.</param>
    public static PhaseScope PhaseUnlessInPhase(string name) =>
        _current is { _phase: null } current ? current.Enter(name) : default;

    /// <summary>Marks the start of a Kit call, which also has its own phase: what Kit does is not the script's code.</summary>
    internal static void EnterKit()
    {
        if (_current is not { } current)
            return;
        current._kit.Push(current.Enter("kit"));
        EnterCall();
    }

    /// <summary>Records the call that the last <see cref="EnterKit"/> started.</summary>
    internal static void ExitKit(string member)
    {
        ExitCall(member);
        if (_current is { } current && current._kit.TryPop(out var scope))
            scope.Dispose();
    }

    /// <summary>Marks the start of a member call.</summary>
    internal static void EnterCall() => _current?._open.Push((Stopwatch.GetTimestamp(), 0));

    /// <summary>Records the call that the last <see cref="EnterCall"/> started.</summary>
    internal static void ExitCall(string member)
    {
        if (_current is not { } current || !current._open.TryPop(out var call))
            return;
        var elapsed = Stopwatch.GetTimestamp() - call.Start;
        var (count, ticks) = current._calls.GetValueOrDefault(member);
        current._calls[member] = (count + 1, ticks + elapsed - call.Children);
        if (current._open.TryPop(out var parent))
            current._open.Push((parent.Start, parent.Children + elapsed));
    }

    /// <summary>The phases in the order they first began, in whole milliseconds (rounded down).</summary>
    public IReadOnlyList<(string Name, long Ms)> Phases()
    {
        var now = Stopwatch.GetTimestamp();
        return [.. _phaseOrder.Select(name =>
            (name, Milliseconds(_phases.GetValueOrDefault(name) + (name == _key ? now - _since : 0))))];
    }

    /// <summary>The members with the most self time, then one entry summing the rest.</summary>
    public IReadOnlyList<(string Member, long Count, long Ms)> Calls()
    {
        var ordered = _calls.OrderByDescending(call => call.Value.Ticks).ThenBy(call => call.Key, StringComparer.Ordinal).ToArray();
        var top = ordered.Take(TopMembers).Select(call => (call.Key, call.Value.Count, Milliseconds(call.Value.Ticks))).ToList();
        if (ordered.Length > TopMembers)
        {
            var rest = ordered.Skip(TopMembers).ToArray();
            top.Add((OtherMembers, rest.Sum(call => call.Value.Count), Milliseconds(rest.Sum(call => call.Value.Ticks))));
        }
        return top;
    }

    /// <inheritdoc/>
    public void Dispose() => _current = _previous;

    internal void Leave(string? region, string? phase) => Switch(region, phase);

    private static long Milliseconds(long ticks) => (long)Stopwatch.GetElapsedTime(0, ticks).TotalMilliseconds;

    private PhaseScope Enter(string name)
    {
        var outer = _phase;
        Switch(_region, name);
        return new PhaseScope(this, outer);
    }

    private void Switch(string? region, string? phase)
    {
        var now = Stopwatch.GetTimestamp();
        if (_key is { } previous)
            _phases[previous] += now - _since;
        (_region, _phase) = (region, phase);
        _key = phase is null ? region : region is null ? phase : region + "/" + phase;
        if (_key is not null && _phases.TryAdd(_key, 0))
            _phaseOrder.Add(_key);
        _since = now;
    }

    /// <summary>One phase's extent; disposing it resumes the enclosing phase.</summary>
    public readonly struct PhaseScope : IDisposable, IEquatable<PhaseScope>
    {
        private readonly JobMeasurements? _owner;
        private readonly string? _outer;

        internal PhaseScope(JobMeasurements owner, string? outer)
        {
            _owner = owner;
            _outer = outer;
        }

        /// <inheritdoc/>
        public void Dispose() => _owner?.Switch(_owner._region, _outer);

        /// <inheritdoc/>
        public bool Equals(PhaseScope other) => _owner == other._owner && _outer == other._outer;

        /// <inheritdoc/>
        public override bool Equals(object? obj) => obj is PhaseScope other && Equals(other);

        /// <inheritdoc/>
        public override int GetHashCode() => HashCode.Combine(_owner, _outer);

        /// <summary>Whether two scopes are the same.</summary>
        public static bool operator ==(PhaseScope left, PhaseScope right) => left.Equals(right);

        /// <summary>Whether two scopes differ.</summary>
        public static bool operator !=(PhaseScope left, PhaseScope right) => !left.Equals(right);
    }
}

/// <summary>The script's extent; disposing it ends it.</summary>
public readonly struct SnippetScope : IDisposable, IEquatable<SnippetScope>
{
    private readonly JobMeasurements? _owner;
    private readonly string? _after;
    private readonly string? _phase;

    internal SnippetScope(JobMeasurements owner, string? after, string? phase)
    {
        _owner = owner;
        _after = after;
        _phase = phase;
    }

    /// <inheritdoc/>
    public void Dispose() => _owner?.Leave(_after, _phase);

    /// <inheritdoc/>
    public bool Equals(SnippetScope other) => _owner == other._owner && _after == other._after && _phase == other._phase;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is SnippetScope other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(_owner, _after, _phase);

    /// <summary>Whether two scopes are the same.</summary>
    public static bool operator ==(SnippetScope left, SnippetScope right) => left.Equals(right);

    /// <summary>Whether two scopes differ.</summary>
    public static bool operator !=(SnippetScope left, SnippetScope right) => !left.Equals(right);
}

/// <summary>
/// What the worker's instrumented scripts call around each SolidWorks and Kit member (<c>CallInstrumentation</c> in the
/// worker). Public only because a compiled script is a separate assembly; a script cannot name it, as it does not reference
/// this assembly.
/// </summary>
public static class ScriptCallProbe
{
    /// <summary>Before a member call.</summary>
    public static void Enter() => JobMeasurements.EnterCall();

    /// <summary>After a member call, also when it threw.</summary>
    /// <param name="member">The member's type and name.</param>
    public static void Exit(string member) => JobMeasurements.ExitCall(member);

    /// <summary>Before a Kit call.</summary>
    public static void EnterKit() => JobMeasurements.EnterKit();

    /// <summary>After a Kit call, also when it threw.</summary>
    /// <param name="member">The member's type and name.</param>
    public static void ExitKit(string member) => JobMeasurements.ExitKit(member);
}
