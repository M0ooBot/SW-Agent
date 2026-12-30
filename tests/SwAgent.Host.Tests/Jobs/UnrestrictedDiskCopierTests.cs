using SwAgent.Core.Ipc;
using SwAgent.Host.Jobs;
using Xunit;
using static SwAgent.Host.Jobs.UnrestrictedDiskCopier;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>The disk copies taken off the STA (SPEC/11 §7.3 item 2): order, failures, the thread bound and cancellation.</summary>
public sealed class UnrestrictedDiskCopierTests
{
    private static Item[] Items(int count) =>
        [.. Enumerable.Range(0, count).Select(index => new Item($"source{index}", $"copy{index}", false, false))];

    private static UnrestrictedDiskCopy Done(Item item) => new(item.Source, item.Copy, 1, new string('a', 64), item.Target, item.Output);

    [Fact]
    public void Copies_and_failures_keep_the_order_of_the_files_and_at_most_four_run_at_once()
    {
        var running = 0;
        var most = 0;
        using var copier = new UnrestrictedDiskCopier(Items(20), CancellationToken.None, item =>
        {
            var now = Interlocked.Increment(ref running);
            lock (this)
                most = Math.Max(most, now);
            Thread.Sleep(5);
            Interlocked.Decrement(ref running);
            return item.Source is "source3" or "source11" ? throw new IOException("locked") : Done(item);
        });

        var (copies, failures) = copier.Wait();

        Assert.Equal(Items(20).Where(item => item.Source is not ("source3" or "source11")).Select(item => item.Source),
            copies.Select(copy => copy.Source));
        Assert.Equal(["source3: locked", "source11: locked"], failures);
        Assert.InRange(most, 1, Parallelism);
    }

    [Fact]
    public void Cancelling_starts_no_further_file_and_returns_only_after_the_ones_in_progress()
    {
        using var cancel = new CancellationTokenSource();
        var finished = 0;
        var started = 0;
        using var copier = new UnrestrictedDiskCopier(Items(40), cancel.Token, item =>
        {
            if (Interlocked.Increment(ref started) == 1)
                cancel.Cancel();
            Thread.Sleep(20);
            Interlocked.Increment(ref finished);
            return Done(item);
        });

        Assert.ThrowsAny<OperationCanceledException>(() => copier.Wait());
        Assert.Equal(started, finished);
        Assert.InRange(started, 1, Parallelism);
    }

    [Fact]
    public void The_first_real_error_is_reported_not_the_cancellation_it_causes()
    {
        // Which worker takes the failing file is up to the thread pool, so it is tried many times.
        for (var attempt = 0; attempt < 25; attempt++)
        {
            using var others = new CountdownEvent(Parallelism - 1);
            using var copier = new UnrestrictedDiskCopier(Items(40), CancellationToken.None, item =>
            {
                if (item.Source == "source3")
                {
                    others.Wait(TestContext.Current.CancellationToken);
                    throw new InvalidOperationException("broken");
                }
                if (item.Source is "source0" or "source1" or "source2")
                    others.Signal();
                Thread.Sleep(5);
                return Done(item);
            });

            Assert.Equal("broken", Assert.ThrowsAny<Exception>(() => copier.Wait()).Message);
        }
    }

    [Fact]
    public void Disposing_without_waiting_leaves_no_copy_running()
    {
        var started = 0;
        var finished = 0;
        using var entered = new ManualResetEventSlim();
        var copier = new UnrestrictedDiskCopier(Items(40), CancellationToken.None, item =>
        {
            Interlocked.Increment(ref started);
            entered.Set();
            Thread.Sleep(20);
            Interlocked.Increment(ref finished);
            return Done(item);
        });
        entered.Wait(TestContext.Current.CancellationToken);

        copier.Dispose();

        Assert.Equal(Volatile.Read(ref started), Volatile.Read(ref finished));
        Assert.True(finished < 40);
    }

    [Fact]
    public void A_copy_is_read_back_and_hashed_and_a_missing_source_is_a_failure()
    {
        var folder = Directory.CreateTempSubdirectory("SwAgentDiskCopier");
        try
        {
            var source = Path.Combine(folder.FullName, "a.SLDPRT");
            File.WriteAllText(source, "abc");
            var missing = Path.Combine(folder.FullName, "gone.SLDPRT");
            using var copier = new UnrestrictedDiskCopier(
                [new(source, Path.Combine(folder.FullName, "a-copy"), true, false), new(missing, Path.Combine(folder.FullName, "gone-copy"), false, false)],
                CancellationToken.None);

            var (copies, failures) = copier.Wait();

            var copy = Assert.Single(copies);
            Assert.Equal((3L, "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", true), (copy.Length, copy.Sha256, copy.Target));
            Assert.StartsWith(missing + ": ", Assert.Single(failures), StringComparison.Ordinal);
        }
        finally { folder.Delete(recursive: true); }
    }
}
