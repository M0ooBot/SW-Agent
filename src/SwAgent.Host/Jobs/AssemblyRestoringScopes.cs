using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;

namespace SwAgent.Host.Jobs;

/// <summary>Observes temporary pose changes at native rebuilds and verifies each restoring scope on exit.</summary>
internal sealed class AssemblyRestoringScopes(ModelDoc2 model, string target, string documentRef, double tolerance,
    Action<JobFinding> report, CancellationToken cancel)
{
    private readonly List<RestoringScope> _scopes = [];
    private readonly Dictionary<string, AssemblyStateChange<AssemblyOccurrence>> _returned = new(StringComparer.Ordinal);
    private readonly AssemblyScopeFailure _failure = new();
    private AssemblyRebuildSubscription? _rebuild;
    private bool _sampling;
    private bool _unwinding;
    private readonly int _staThread = System.Environment.CurrentManagedThreadId;
    internal int NativeRebuildSamples { get; private set; }

    internal AssemblyStateChange<AssemblyOccurrence>[] Returned => [.. _returned.Values];

    internal IDisposable Begin()
    {
        RequireSta();
        if (_scopes.Count >= 16) throw new IOException("The assembly restoring scope nesting limit was reached.");
        var scope = new RestoringScope(this, AgentAssemblySnapshot.Read(model, cancel));
        _rebuild ??= new(model, Rebuilt);
        _scopes.Add(scope);
        return scope;
    }

    internal void Observe()
    {
        RequireSta();
        if (_scopes.Count == 0)
            throw new InvalidOperationException("ObserveMotion requires an open assembly restoring scope.");
        if (_sampling)
            return;
        _sampling = true;
        try
        {
            using var reads = new AssemblyReads();
            var extension = reads.Keep(model.Extension);
            var assembly = (AssemblyDoc)model;
            OccurrenceIdentityIndex<Component2>? suppressed = null;
            foreach (var scope in _scopes)
            {
                foreach (var before in scope.Baseline.Components)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (before.Transform is null ||
                        AgentAssemblySnapshot.ResolveOccurrence(assembly, extension, before.Identity, reads, FindSuppressed) is not Component2 component)
                        continue; // disappearance is checked by the complete exit witness
                    var pose = reads.Keep(component.Transform2)?.ArrayData;
                    if (pose is not null && (pose is not double[] frame || frame.Length != 16 || frame.Any(value => !double.IsFinite(value))))
                        throw new IOException($"The intermediate pose for '{before.Name}' was unreadable.");
                    var observed = before with { Name = component.Name2, Transform = pose as double[] };
                    if (AgentAssemblySnapshot.HasMoved(before, observed, tolerance))
                        scope.Moved.TryAdd(before.Identity, new(before, observed));
                }
            }

            Component2? FindSuppressed(string identity) =>
                (suppressed ??= AgentAssemblySnapshot.SuppressedOccurrences(assembly, extension, reads)).Find(identity);
        }
#pragma warning disable CA1031 // Every failed observation is sticky, including one caught in the snippet.
        catch (Exception failure)
#pragma warning restore CA1031
        {
            _failure.Record(failure);
            throw;
        }
        finally { _sampling = false; }
    }

    private int Rebuilt(object? _)
    {
        // Never propagate a managed exception through the SolidWorks notification sink.
#pragma warning disable CA1031
        try
        {
            RequireSta();
            if (_scopes.Count != 0 && !_sampling)
            {
                Observe();
                NativeRebuildSamples++;
            }
        }
        catch (Exception failure) { _failure.Record(failure); }
#pragma warning restore CA1031
        return 0;
    }

    internal void VerifyCompleted(Exception? bodyFailure)
    {
        if (_scopes.Count != 0)
            _failure.Record(new IOException("An assembly restoring scope escaped the snippet."));
        _failure.Check(() => _rebuild?.Dispose(), propagate: false);
        _rebuild = null;
        try { _failure.RequireClean(bodyFailure); }
        catch (AssemblyVerificationException failure)
        {
            report(new("assemblyScopeObservation", target, $"{NativeRebuildSamples} native rebuild sample(s): {failure.Message}"));
            throw;
        }
    }

    // Exception filters at the script boundary execute before the CLR unwinds its using scopes.
    internal void CaptureUnwinding() => _unwinding = true;

    private void End(RestoringScope scope) => _failure.Check(() => FinalObservation(scope), propagate: !_unwinding);

    private void RequireSta()
    {
        if (System.Environment.CurrentManagedThreadId != _staThread)
            throw new IOException("The assembly restoring observation did not run on its owning STA.");
    }

    private void FinalObservation(RestoringScope scope)
    {
        RequireSta();
        if (_scopes.Count == 0 || !ReferenceEquals(_scopes[^1], scope))
        {
            throw new IOException("Assembly restoring scopes must finish in nesting order.");
        }

        _scopes.RemoveAt(_scopes.Count - 1);
        // Observe the exit even after cancellation or a body exception. This read performs no repair.
        var after = AgentAssemblySnapshot.Read(model, CancellationToken.None);
        var difference = scope.Baseline.Compare(model, after, tolerance);
        var blocker = after.VerifiedStructureBlocker();
        if (blocker is not null || !difference.IsEmpty)
        {
            report(new("assemblyScopeDifference", target, JsonSerializer.Serialize(
                AssemblyObjectReference.Publish(documentRef, difference), AgentWritePreflight.Wire)));
            if (blocker is not null) report(new("assemblyScopeUnsupported", target, blocker));
            throw new AssemblyVerificationException("The assembly restoring scope left changes in its native structural witness.");
        }

        foreach (var pair in scope.Moved)
            _returned.TryAdd(pair.Key, pair.Value);
    }

    private sealed class RestoringScope(AssemblyRestoringScopes owner, AgentAssemblySnapshot baseline) : IDisposable
    {
        private bool _ended;
        internal AgentAssemblySnapshot Baseline { get; } = baseline;
        internal Dictionary<string, AssemblyStateChange<AssemblyOccurrence>> Moved { get; } = new(StringComparer.Ordinal);

        public void Dispose()
        {
            if (_ended) return;
            _ended = true;
            owner.End(this);
        }
    }
}

internal sealed class AssemblyScopeFailure
{
    private Exception? _first;

    internal void Record(Exception failure) => _ = Interlocked.CompareExchange(ref _first, failure, null);

    internal void Check(Action observation, bool propagate = true)
    {
#pragma warning disable CA1031 // Preserve any failure even if the caller catches it.
        try { observation(); }
        catch (Exception failure)
#pragma warning restore CA1031
        {
            Record(failure);
            if (propagate)
                throw;
        }
    }

    internal void RequireClean(Exception? bodyFailure = null)
    {
        if (_first is { } failure)
            throw new AssemblyVerificationException($"The temporary assembly edit was not verified. {failure.Message}", failure,
                ReferenceEquals(failure, bodyFailure) ? null : bodyFailure);
        if (bodyFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(bodyFailure).Throw();
    }
}

internal sealed class AssemblyVerificationException(string message, Exception? cause = null, Exception? bodyFailure = null)
    : IOException(bodyFailure is null ? message : $"{message} Snippet failure: {bodyFailure.Message}",
        bodyFailure is null ? cause : new AggregateException(bodyFailure, cause!));
