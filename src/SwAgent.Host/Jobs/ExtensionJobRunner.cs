using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using SwAgent.Core;
using SwAgent.Core.Extensions;
using SwAgent.Core.Ipc;
using SwAgent.Core.Timing;
using SwAgent.Extensions;
using SwAgent.Host.Connection;
using SwAgent.Host.Journal;

namespace SwAgent.Host.Jobs;

internal sealed class ExtensionExecutionException(ExtensionInvocation invocation, Exception cause, JsonElement? result)
    : Exception($"Extension '{invocation.Id}' ({invocation.Version}), entry '{invocation.Entry}': " +
        $"{cause.GetType().Name}: {SnippetWireLimits.Clip(cause.Message, 3500)}", cause)
{
    public JsonElement? Result { get; } = Limit(result);

    private static JsonElement? Limit(JsonElement? result)
    {
        if (result is not { ValueKind: not JsonValueKind.Undefined } data)
            return null;
        try
        {
            using var writer = new Utf8JsonWriter(new FailureBuffer());
            data.WriteTo(writer);
            writer.Flush();
            return data;
        }
        catch (OverflowException)
        {
            return JsonSerializer.SerializeToElement(new
            {
                truncated = true,
                summary = "The extension failure result exceeded the inline size limit.",
            });
        }
    }

    // Refuse a large writer request before allocation, including when one JSON string is larger than the worker frame.
    private sealed class FailureBuffer : IBufferWriter<byte>
    {
        private readonly byte[] _bytes = new byte[ResultJson.CapCharacters - 4000];
        private int _used;

        public void Advance(int count) => _used += count;

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            if (Math.Max(1, sizeHint) > _bytes.Length - _used)
                throw new OverflowException("The structured extension failure exceeded its inline JSON limit.");
            return _bytes.AsMemory(_used);
        }

        public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;
    }
}

internal static class ExtensionJobRunner
{
    // Accessed only by the SolidWorks STA. Lifetime is the worker process, not the job.
    private static readonly Dictionary<(string Id, string Version, string? Digest), List<ExtensionLoadContext>> Contexts = [];

    internal static void RecordUnhandled(string inflightDirectory, object exception)
    {
        if (exception is not Exception failure)
            return;
        foreach (var frame in new StackTrace(failure).GetFrames())
        {
            if (frame.GetMethod()?.Module.Assembly is not { } assembly ||
                AssemblyLoadContext.GetLoadContext(assembly) is not ExtensionLoadContext loader)
                continue;
            try
            {
                Directory.CreateDirectory(inflightDirectory);
                File.WriteAllText(Path.Combine(inflightDirectory,
                    $"extension-fault-{Environment.ProcessId.ToString(CultureInfo.InvariantCulture)}.txt"), loader.Id);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Best effort during an unhandled process failure.
            }
            break;
        }
    }

    internal static void Execute(ExtensionInvocation invocation, Dictionary<string, string> files,
        IKitRuntime runtime, ScriptContext context, Action<long> reportLoad, Action? startedJob = null)
    {
        runtime.Cancel.ThrowIfCancellationRequested();
        startedJob?.Invoke();
        try
        {
            var key = (invocation.Id, invocation.Version, invocation.Digest);
            if (!Contexts.TryGetValue(key, out var candidates))
                Contexts.Add(key, candidates = []);
            // Development copies have no release digest. Match the pinned files and path as well.
            if (candidates.Find(context => context.MatchesLibrary(invocation)) is not { } loader)
            {
                loader = new ExtensionLoadContext(invocation, files);
                candidates.Add(loader);
            }
            using (KitRuntime.Install(runtime))
            {
                var started = Stopwatch.GetTimestamp();
                var entry = loader.EntryAssembly().GetType(invocation.Type, throwOnError: true)!;
                var instance = (IExtensionJob)Activator.CreateInstance(entry)!;
                reportLoad((long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                SnippetOptionWatch.Around(() =>
                {
                    using (JobMeasurements.Snippet())
                        instance.Run(new ExtensionJobContext(context, invocation.Job));
                }, runtime.Cancel);
                context.ValidateResult();
                runtime.Cancel.ThrowIfCancellationRequested();
            }
        }
        catch (Exception error) when ((error is not OperationCanceledException || !runtime.Cancel.IsCancellationRequested) &&
            AgentWriteAct.CaptureAssemblyUnwinding(runtime))
        {
            var cause = error is TargetInvocationException { InnerException: { } inner } ? inner : error;
            if (ComErrors.IsDisconnect(cause) || ComErrors.IsServerFault(cause))
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cause).Throw();
            throw new ExtensionExecutionException(invocation, cause, (cause as ExtensionJobFailedException)?.Result);
        }
    }

    internal sealed class ExtensionLoadContext(ExtensionInvocation library, Dictionary<string, string> files)
        : AssemblyLoadContext($"extension:{library.Id}:{library.Version}")
    {
        // Keep only package state for the life of the worker; the descriptor's Job is never used here.
        private readonly string _version = library.Version;
        private readonly string? _digest = library.Digest;
        private readonly string _workerDirectory = library.WorkerDirectory;
        private readonly Dictionary<string, string> _hashes = library.WorkerHashes;
        private readonly ExtensionInvocation _files = library with { Job = default, Summary = [] };
        private readonly string _entryAssembly = files.Single(entry =>
            entry.Value.Equals(library.Assembly, StringComparison.OrdinalIgnoreCase)).Key;

        internal string Id => _files.Id;

        internal void RequireSameLibrary(ExtensionInvocation invocation)
        {
            if (!MatchesLibrary(invocation))
                throw new FileLoadException($"Worker recycle required before loading changed files for extension '{invocation.Id}'.");
        }

        internal bool MatchesLibrary(ExtensionInvocation invocation) =>
            invocation.Id == Id && invocation.Version == _version && invocation.Digest == _digest &&
            string.Equals(invocation.Assembly, _files.Assembly, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(invocation.WorkerDirectory, _workerDirectory, StringComparison.OrdinalIgnoreCase) &&
            invocation.WorkerHashes.Count == _hashes.Count &&
            _hashes.All(file => invocation.WorkerHashes.TryGetValue(file.Key, out var hash) && hash == file.Value);

        internal Assembly EntryAssembly() => LoadFromAssemblyName(new AssemblyName(_entryAssembly));

        protected override Assembly Load(AssemblyName name)
        {
            if (WorkerLibraryFiles.IsShared(name.Name!))
                return Default.LoadFromAssemblyName(name);
            if (!files.TryGetValue(name.Name!, out var file))
                throw new FileNotFoundException($"Extension dependency '{name.Name}' is missing from the recorded worker files.", name.Name);
            using var bytes = new MemoryStream(WorkerLibraryFiles.ReadChecked(_files, file), writable: false);
            return LoadFromStream(bytes);
        }

        protected override nint LoadUnmanagedDll(string unmanagedDllName) =>
            throw new DllNotFoundException($"Extension '{_files.Id}' cannot load unmanaged library '{unmanagedDllName}'.");
    }
}
