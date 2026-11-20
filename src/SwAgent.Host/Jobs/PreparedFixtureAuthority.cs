#if DEBUG
using System.Diagnostics;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal readonly record struct FixtureGeneration(int Pid, DateTimeOffset Started)
{
    internal static FixtureGeneration Read(ISldWorks app)
    {
        var pid = app.GetProcessID();
        using var process = Process.GetProcessById(pid);
        return new(pid, new DateTimeOffset(process.StartTime));
    }
}

/// <summary>Authorization for a complete, prepared fixture set. No caller-provided path or
/// a model reopened under the same title establishes ownership by itself.</summary>
internal sealed class PreparedFixtureAuthority : IDisposable
{
    private readonly FixtureGeneration _generation;
    private readonly IReadOnlyDictionary<string, FileObjectIdentity> _created;
    private readonly Dictionary<string, LiveFixture> _live = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    internal PreparedFixtureAuthority(FixtureGeneration generation, IReadOnlyDictionary<string, FileObjectIdentity> created)
    {
        _generation = generation;
        _created = created;
    }

    internal void RequirePath(FixtureGeneration generation, string path, Func<string, FileObjectIdentity> inspect)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_generation != generation || !_created.TryGetValue(path, out var created) || inspect(path) != created)
            throw new InvalidOperationException("The probe can act only on its original prepared fixture in the same SolidWorks generation.");
    }

    internal T Act<T>(FixtureGeneration generation, string path, nint model, Func<string, FileObjectIdentity> inspect,
        Func<T> action)
    {
        RequirePath(generation, path, inspect);
        if (model == 0 || !_live.TryGetValue(path, out var tracked) || tracked.Pointer != model)
            throw new InvalidOperationException("The open model is not the fixture object opened by the probe.");
        return action();
    }

    internal void RecordOpen(FixtureGeneration generation, string path, nint model,
        Func<string, FileObjectIdentity> inspect, Action<nint> release)
    {
        RequirePath(generation, path, inspect);
        if (model == 0 || !_live.TryAdd(path, new(model, release)))
            throw new InvalidOperationException("The probe did not open a new fixture object at the expected path.");
    }

    internal void RecordOpen(FixtureGeneration generation, string path, ModelDoc2 model)
    {
        if (!string.Equals(path, model.GetPathName(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The probe did not open the expected path.");
        var identity = Marshal.GetIUnknownForObject(model);
        try { RecordOpen(generation, path, identity, FileObjectIdentity.Read, pointer => Marshal.Release(pointer)); }
        catch
        {
            Marshal.Release(identity);
            throw;
        }
    }

    internal T Act<T>(FixtureGeneration generation, string path, ModelDoc2 model, Func<T> action)
    {
        if (!string.Equals(path, model.GetPathName(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The model does not identify the prepared path.");
        var identity = Marshal.GetIUnknownForObject(model);
        try { return Act(generation, path, identity, FileObjectIdentity.Read, action); }
        finally { Marshal.Release(identity); }
    }

    internal void ForgetOpen(string path)
    {
        if (_live.Remove(path, out var identity))
            identity.Release(identity.Pointer);
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var identity in _live.Values)
            identity.Release(identity.Pointer);
        _live.Clear();
    }

    private sealed record LiveFixture(nint Pointer, Action<nint> Release);
}
#endif
