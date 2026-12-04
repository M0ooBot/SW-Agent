using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static SwAgent.Win32.Files.FileObservationNative;

namespace SwAgent.Win32.Files;

/// <summary>Owns one completion thread for an observation. A break must release the file before
/// any STA or job code consumes the finding, because some NTFS operations wait for this release.</summary>
internal sealed class FileOplockPort : IDisposable
{
    private readonly ConcurrentDictionary<nuint, FileOplock> _pending = new();
    private readonly object _registration = new();
    private readonly Queue<TaskCompletionSource> _fences = new();
    private readonly Func<bool>? _beforeDequeue;
    private readonly Action? _fenceQueued;
    private readonly nint _port;
    private readonly Thread _thread;
    private int? _failure;
    private bool _closing;
    private bool _portOpen = true;

    internal FileOplockPort(Func<bool>? beforeDequeue = null, Action? fenceQueued = null)
    {
        _beforeDequeue = beforeDequeue;
        _fenceQueued = fenceQueued;
        _port = CreateIoCompletionPort(-1, 0, 0, 1);
        if (_port == 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());

        _thread = new Thread(ReleaseBreaks) { Name = "SwAgent file oplock release", IsBackground = true };
        try { _thread.Start(); }
        catch
        {
            CloseHandle(_port);
            throw;
        }
    }

    internal int? Failure
    {
        get { lock (_registration) return _failure; }
    }

    // With one consumer, the marker is acknowledged only after every earlier packet has been
    // processed. Windows need not expose an OVERLAPPED completion status until dequeue.
    internal void Fence(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var fence = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_registration)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            if (_failure is not null)
                return;
            if (!PostQueuedCompletionStatus(_port, 0, 0, 0))
            {
                _failure = Marshal.GetLastPInvokeError();
                ClosePort();
                return;
            }
            _fences.Enqueue(fence);
        }

        _fenceQueued?.Invoke();
        fence.Task.WaitAsync(cancellationToken).GetAwaiter().GetResult();
    }

    internal void Associate(SafeFileHandle file, nuint key, FileOplock oplock)
    {
        lock (_registration)
        {
            if (_failure is { } error)
                throw new Win32Exception(error, "The file oplock completion port lost coverage.");
            if (CreateIoCompletionPort(file.DangerousGetHandle(), _port, key, 0) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            if (!_pending.TryAdd(key, oplock))
                throw new InvalidOperationException("Duplicate file oplock completion key.");
        }
    }

    internal void Forget(nuint key) => _pending.TryRemove(key, out _);

    public void Dispose()
    {
        // The owner always cancels and drains its file requests first. Closing the port then wakes
        // GetQueuedCompletionStatus with a null overlapped pointer.
        lock (_registration)
        {
            _closing = true;
            ClosePort();
            ReleaseFences();
        }
        _thread.Join();
    }

    private void ReleaseBreaks()
    {
        while (true)
        {
            if (_beforeDequeue?.Invoke() == false)
            {
                LoseCoverage(6); // ERROR_INVALID_HANDLE
                return;
            }

            var success = GetQueuedCompletionStatus(_port, out var bytes, out var key, out var overlapped, Infinite);
            var error = success ? 0 : Marshal.GetLastPInvokeError();
            if (success && overlapped == 0 && key == 0)
            {
                lock (_registration)
                {
                    if (_fences.TryDequeue(out var fence))
                        fence.SetResult();
                }
                continue;
            }
            if (overlapped == 0 || !_pending.TryRemove(key, out var oplock))
            {
                LoseCoverage(error);
                return;
            }
            oplock.Complete(success, bytes, error);
        }
    }

    private void LoseCoverage(int error)
    {
        FileOplock[] requests;
        lock (_registration)
        {
            if (_closing)
                return;
            _failure ??= error;
            ClosePort();
            ReleaseFences();
            requests = [.. _pending.Values];
            _pending.Clear();
        }
        foreach (var request in requests)
            request.ReleaseAfterPortFailure();
        foreach (var request in requests)
            request.DrainAfterPortFailure(error);
    }

    // Called with the registration lock held after publishing failure or disposal.
    private void ReleaseFences()
    {
        while (_fences.TryDequeue(out var fence))
            fence.SetResult();
    }

    // Called with the registration lock held. A port can be closed while GQCS is waiting.
    private void ClosePort()
    {
        if (!_portOpen)
            return;
        _portOpen = false;
        CloseHandle(_port);
    }
}

/// <summary>One outstanding, one-shot file oplock request. The completion port thread is its only consumer.</summary>
internal sealed unsafe class FileOplock : IDisposable
{
    private readonly object _gate = new();
    private readonly SafeFileHandle _file;
    private Request* _request;
    private EventWaitHandle? _completedEvent;
    private bool _posted;
    private FileObservationFinding? _completion;

    private struct Request
    {
        internal NativeOverlapped Overlapped;
        internal OplockInput Input;
        internal OplockOutput Output;
    }

    private FileOplock(string path, SafeFileHandle file, bool directory)
    {
        Path = path;
        IsDirectory = directory;
        _file = file;
    }

    internal string Path { get; }
    internal bool IsDirectory { get; }
    internal FileId Identity { get; private set; }

    internal static FileOplock Arm(string path, FileOplockPort port, bool directory = false, uint level = CacheReadAndHandle)
    {
        // Request the oplock before any other operation on the new handle.
        var file = directory ? OpenOrdinaryDirectory(path) : OpenForOplock(path);
        var operation = new FileOplock(path, file, directory);
        try
        {
            operation.Submit(port, level);
            if (!GetFileInformationByHandleEx(file, FileIdInfo, out var identity, (uint)sizeof(FileId)))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            operation.Identity = identity;
            return operation;
        }
        catch (ObjectDisposedException error)
        {
            operation.Dispose();
            throw new IOException("The file oplock broke while reading the armed identity.", error);
        }
        catch
        {
            operation.Dispose();
            throw;
        }
    }

    private void Submit(FileOplockPort port, uint level)
    {
        lock (_gate)
        {
            _request = (Request*)NativeMemory.AllocZeroed((nuint)sizeof(Request));
            // Explicitly signal actual native completion even if the port fails before dequeue.
            _completedEvent = new EventWaitHandle(false, EventResetMode.ManualReset);
            _request->Overlapped.EventHandle = _completedEvent.SafeWaitHandle.DangerousGetHandle();
            var key = (nuint)_request;
            port.Associate(_file, key, this);
            _request->Input = new OplockInput { Version = 1, Length = (ushort)sizeof(OplockInput), Level = level, Flags = OplockRequest };
            var synchronous = DeviceIoControl(_file, RequestOplock, &_request->Input, (uint)sizeof(OplockInput),
                &_request->Output, (uint)sizeof(OplockOutput), 0, &_request->Overlapped);
            var error = synchronous ? 0 : Marshal.GetLastPInvokeError();
            _posted = synchronous || error == IoPending;
            if (!_posted)
                port.Forget(key);
            if (error != IoPending)
                throw new Win32Exception(error, synchronous ? "The oplock completed while it was being armed." : null);
        }
    }

    internal FileObservationFinding? ReadCompletion()
    {
        lock (_gate)
        {
            if (_completion is not null)
                return _completion;
            if (!_posted)
                return Finding(FileObservationFindingKind.CoverageLost, "The oplock is no longer active.");

            return null;
        }
    }

    internal void Complete(bool success, uint bytes, int error)
    {
        lock (_gate)
        {
            _completion = DescribeCompletion(success, bytes, error);
            // Closing also acknowledges an RH break. Do this before notifying the observer.
            Release();
            Monitor.PulseAll(_gate);
        }
    }

    internal void ReleaseAfterPortFailure()
    {
        lock (_gate)
        {
            if (_posted && !_file.IsClosed)
                CancelIoEx(_file, &_request->Overlapped);
            _file.Dispose();
        }
    }

    internal void DrainAfterPortFailure(int error)
    {
        lock (_gate)
        {
            _completion = Finding(FileObservationFindingKind.CoverageLost,
                "The file oplock completion port lost coverage.", error);
            // The event records native completion independently of the completion status block.
            // No port consumer is left to update the OVERLAPPED status or release these buffers.
            if (_posted)
                _completedEvent!.WaitOne();
            Release();
            Monitor.PulseAll(_gate);
        }
    }

    internal void Cancel()
    {
        lock (_gate)
        {
            if (_posted && !_file.IsClosed)
                CancelIoEx(_file, &_request->Overlapped);
        }
    }

    public void Dispose()
    {
        Cancel();
        lock (_gate)
        {
            while (_posted)
                Monitor.Wait(_gate);
            Release();
        }
    }

    private void Release()
    {
        _file.Dispose();
        _completedEvent?.Dispose();
        _completedEvent = null;
        NativeMemory.Free(_request);
        _request = null;
        _posted = false;
    }

    private FileObservationFinding DescribeCompletion(bool success, uint bytes, int error) =>
        success && bytes == sizeof(OplockOutput) && _request->Output.Version == 1 &&
        _request->Output.Length == sizeof(OplockOutput) && _request->Output.OriginalLevel == _request->Input.Level
            ? Finding(FileObservationFindingKind.OplockBroken, "Windows broke the filesystem oplock.")
            : Finding(FileObservationFindingKind.CoverageLost, "The oplock ended unexpectedly.", error);

    private FileObservationFinding Finding(FileObservationFindingKind kind, string evidence, int? error = null) =>
        new(Path, kind, evidence, error);
}
