using System.IO;

namespace SwAgent.Bridge.Knowledge;

/// <summary>
/// The knowledge lock (SPEC/03 §13.1): the file <c>&lt;data root&gt;\knowledge.lock</c>, opened with
/// <see cref="FileShare.None"/> and held open for a whole operation by every writer of <c>skills*</c>, <c>index\</c>,
/// <c>cache\knowledge-update.json</c> and <c>plugin\</c> (the bridge's knowledge queue, the CLI modes). A file, not a
/// named mutex: a mutex must be released on the thread that took it, while the operations are async. Windows closes
/// the handle when a process dies, so there is no abandoned state; every holder runs the start-up repair first, which
/// cleans up after a holder that died. Lookups never take it.
/// </summary>
internal sealed class KnowledgeLock : IDisposable
{
    /// <summary>How often a waiter tries again.</summary>
    public static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>How long a CLI mode waits before it gives up (SPEC/03 §13.1).</summary>
    public static readonly TimeSpan CliWait = TimeSpan.FromMinutes(5);

    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LockViolation = unchecked((int)0x80070021);

    private readonly FileStream _file;

    private KnowledgeLock(FileStream file) => _file = file;

    /// <summary>Takes the lock if nobody holds it.</summary>
    /// <param name="path">The lock file (<see cref="Core.DataRoot.KnowledgeLockPath"/>); its folder is created.</param>
    /// <returns>The lock, or null while another holder has it.</returns>
    /// <exception cref="IOException">The file cannot be opened for another reason.</exception>
    /// <exception cref="UnauthorizedAccessException">The file cannot be opened.</exception>
    public static KnowledgeLock? TryAcquire(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        try
        {
            return new KnowledgeLock(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None));
        }
        catch (IOException ex) when (ex.HResult is SharingViolation or LockViolation)
        {
            return null;
        }
    }

    /// <summary>Takes the lock, trying again every <see cref="RetryInterval"/> while another holder has it.</summary>
    /// <param name="path">The lock file.</param>
    /// <param name="timeout">How long to wait; null waits until cancelled.</param>
    /// <param name="cancellationToken">Stops the wait.</param>
    /// <returns>The lock.</returns>
    /// <exception cref="TimeoutException">Another holder kept it for the whole timeout.</exception>
    public static async Task<KnowledgeLock> AcquireAsync(string path, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            if (TryAcquire(path) is { } taken)
                return taken;
            if (timeout is { } limit && started.Elapsed >= limit)
                throw new TimeoutException("SW-Agent is installing knowledge; try again.");
            await Task.Delay(RetryInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Releases the lock.</summary>
    public void Dispose() => _file.Dispose();
}
