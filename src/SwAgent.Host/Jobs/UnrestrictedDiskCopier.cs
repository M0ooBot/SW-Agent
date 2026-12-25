using System.Security.Cryptography;
using SwAgent.Core.Ipc;

namespace SwAgent.Host.Jobs;

/// <summary>
/// The disk copies of an unrestricted snippet (SPEC/11 §7.3 item 2), taken on a few thread-pool threads while the STA reads the
/// session. File system only, never SolidWorks. Each file is copied, flushed to disk, read back and hashed. <see cref="Wait"/>
/// returns only when every file is done, and disposing stops further files and waits for the ones in progress, so no copy
/// outlives the act.
/// </summary>
internal sealed class UnrestrictedDiskCopier : IDisposable
{
    internal const int Parallelism = 4;

    internal sealed record Item(string Source, string Copy, bool Target, bool Output);

    private readonly Item[] _items;
    private readonly UnrestrictedDiskCopy?[] _copies;
    private readonly string?[] _failures;
    private readonly Func<Item, UnrestrictedDiskCopy> _copy;
    private readonly CancellationToken _cancel;
    private readonly CancellationTokenSource _stop;
    private readonly Task _workers;
    private int _next = -1;

    internal UnrestrictedDiskCopier(Item[] items, CancellationToken cancel, Func<Item, UnrestrictedDiskCopy>? copy = null)
    {
        _items = items;
        _copies = new UnrestrictedDiskCopy?[items.Length];
        _failures = new string?[items.Length];
        _copy = copy ?? CopyFile;
        _cancel = cancel;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        _workers = Task.WhenAll(Enumerable.Range(0, Math.Min(Parallelism, items.Length))
            .Select(_ => Task.Run(Work, CancellationToken.None)).ToArray());
    }

    /// <summary>The copies and the failures, each in the order of the files. Throws when the job was cancelled.</summary>
    internal (UnrestrictedDiskCopy[] Copies, string[] Failures) Wait()
    {
        try { _workers.GetAwaiter().GetResult(); }
        catch (OperationCanceledException)
        {
            _cancel.ThrowIfCancellationRequested();
            throw;
        }
        _cancel.ThrowIfCancellationRequested();
        return ([.. _copies.OfType<UnrestrictedDiskCopy>()], [.. _failures.OfType<string>()]);
    }

    public void Dispose()
    {
        _stop.Cancel();
        // Waits without throwing: a failure here must not replace the exception that is unwinding the act.
        ((IAsyncResult)_workers).AsyncWaitHandle.WaitOne();
        _ = _workers.Exception;
        _stop.Dispose();
    }

    private void Work()
    {
        for (var index = Interlocked.Increment(ref _next); index < _items.Length; index = Interlocked.Increment(ref _next))
        {
            _stop.Token.ThrowIfCancellationRequested();
            var item = _items[index];
            try { _copies[index] = _copy(item); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _failures[index] = $"{item.Source}: {error.Message}";
            }
            catch
            {
                _stop.Cancel();
                throw;
            }
        }
    }

    private static UnrestrictedDiskCopy CopyFile(Item item)
    {
        using (var input = new FileStream(item.Source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var output = new FileStream(item.Copy, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            input.CopyTo(output);
            output.Flush(flushToDisk: true);
        }
        using var stream = File.OpenRead(item.Copy);
        var length = stream.Length;
        return new(item.Source, item.Copy, length, Convert.ToHexStringLower(SHA256.HashData(stream)), item.Target, item.Output);
    }
}
