using System.Runtime.ExceptionServices;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Journal;
using SwAgent.Host.Journal;
using SwAgent.Internal;
using SwAgent.Core.Timing;

namespace SwAgent.Host.Jobs;

/// <summary>One rebuild and a readback-verified, crash-safe UI settings scope for a privately owned part.</summary>
internal sealed class JournaledPartBatch : IDisposable
{
    private readonly ISolidWorksSettings _settings;
    private readonly WorkerJournal _journal;
    private readonly string _document;
    private readonly Func<RebuildIssue[]> _issues;
    private readonly Func<bool> _rebuild;
    private readonly Action _requireOwned;
    private readonly Action<RebuildIssue[]> _completed;
    private readonly CancellationToken _cancel;
    private readonly RebuildIssue[] _baseline;
    private readonly List<Action> _restore = [];
    private readonly int _ownerThread = System.Environment.CurrentManagedThreadId;
    private bool _disposed;

    private JournaledPartBatch(ISolidWorksSettings settings, WorkerJournal journal, string document,
        Func<RebuildIssue[]> issues, Func<bool> rebuild, Action requireOwned, Action<RebuildIssue[]> completed,
        CancellationToken cancel)
    {
        _settings = settings;
        _journal = journal;
        _document = document;
        _issues = issues;
        _rebuild = rebuild;
        _requireOwned = requireOwned;
        _completed = completed;
        _cancel = cancel;
        cancel.ThrowIfCancellationRequested();
        requireOwned();
        _baseline = issues();
    }

    internal static JournaledPartBatch Begin(ISldWorks app, ModelDoc2 part, string path, WorkerJournal journal,
        Action requireOwned, Action<RebuildIssue[]> completed, CancellationToken cancel) =>
        Begin(new SldWorksSettings(app), journal, path, () => ReadIssues(part),
            part.EditRebuild3, requireOwned, completed, cancel, hasTreeWindow: part.Visible);

    internal static JournaledPartBatch BeginInMemoryEdit(ISldWorks app, ModelDoc2 part, string title, WorkerJournal journal,
        Action requireOwned, Action requireHolding, Action<RebuildIssue[]> completed, CancellationToken cancel) =>
        Begin(new SldWorksSettings(app), journal, title, () => ReadIssues(part), () =>
        {
            requireHolding();
            return part.EditRebuild3();
        }, requireOwned, completed, cancel, suppressGraphics: false);

    internal static JournaledPartBatch Begin(ISolidWorksSettings settings, WorkerJournal journal, string document,
        Func<RebuildIssue[]> issues, Func<bool> rebuild, Action requireOwned, Action<RebuildIssue[]> completed,
        CancellationToken cancel, bool hasTreeWindow = true, bool suppressGraphics = true)
    {
        // A read scope's entry whose restore did not take is this worker's own: set it back first (#60).
        // The job's live scope may be holding the flag (SPEC/12): the batch nests in it. Any other entry is unrestored.
        if (!CommandInProgressScope.RecoverAbandoned(settings, journal) ||
            journal.Entries.OfType<CommandInProgressEntry>().Any(entry => !CommandInProgressScope.Holds(journal, entry.Id)))
            throw new IOException("A previous CommandInProgress change still needs to be restored before starting a part batch.");
        var batch = new JournaledPartBatch(settings, journal, document, issues, rebuild, requireOwned, completed, cancel);
        try
        {
            batch.SuppressUpdates(hasTreeWindow, suppressGraphics);
            return batch;
        }
#pragma warning disable CA1031 // Try all readback-verified cleanup before propagating a failed begin.
        catch (Exception failure)
#pragma warning restore CA1031
        {
            CompleteOrThrow(failure, batch.Restore());
            throw;
        }
    }

    private void SuppressUpdates(bool hasTreeWindow, bool suppressGraphics)
    {
        if (suppressGraphics && !hasTreeWindow)
        {
            // Hidden documents have no interactive feature-tree window. SolidWorks ignores its setter.
            var original = ReadGraphics(GraphicsTarget.FeatureTreeWindow);
            _restore.Add(() =>
            {
                _requireOwned();
                if (!ReadGraphics(GraphicsTarget.FeatureTreeWindow).SequenceEqual(original))
                    throw new IOException($"The hidden feature-tree window flag changed for '{_document}'.");
            });
        }
        // SolidWorks counts the flag (SPEC/12): the batch sets it only while it reads false, and gives back exactly that one. Inside
        // the job's own hold it leaves the flag alone.
        if (CommandInProgressScope.BorrowForBatch(_journal) is { } borrowed)
        {
            _restore.Add(borrowed.Dispose);
        }
        else if (!_settings.CommandInProgress)
        {
            var command = _journal.BeforeCommandInProgress(false);
            _restore.Add(() =>
            {
                if (CommandInProgressScope.TryGiveBack(_settings, _journal, command))
                    return;
                CommandInProgressScope.Owe(_journal, command);
                throw new IOException("CommandInProgress could not be set back; its journal entry is retried later.");
            });
            SetCommand(true);
        }

        // In-memory edits can target an untitled model. A title cannot identify it after worker
        // replacement, so those scopes only journal the application-wide command setting.
        if (!suppressGraphics)
            return;

        foreach (var target in new[] { GraphicsTarget.View, GraphicsTarget.FeatureTree, GraphicsTarget.FeatureTreeWindow })
        {
            if (target == GraphicsTarget.FeatureTreeWindow && !hasTreeWindow)
                continue;
            var original = ReadGraphics(target);
            if (!original.Contains(true))
                continue;
            var entry = _journal.BeforeGraphics(_document, target, original);
            _restore.Add(() =>
            {
                SetGraphics(target, original);
                _journal.Restored(entry);
            });
            SetGraphics(target, new bool[original.Length]);
        }
    }

    public void Dispose()
    {
        using var phase = JobMeasurements.Phase("rebuild");
        if (!TryFinish())
            return;
        Exception? failed = null;
        RebuildIssue[] findings = [];
        try
        {
            _cancel.ThrowIfCancellationRequested();
            _requireOwned();
            var rebuilt = _rebuild();
            _requireOwned();
            var observed = _issues();
            findings = FindNewIssues(_baseline, observed);
            if (findings.FirstOrDefault(issue => !issue.Warning) is { } error)
                throw new IOException($"Rebuild added an error on feature '{error.Feature}' (type '{error.Type}', code {error.Code}).");
            // EditRebuild3 also reports false for a pre-existing error that our comparison already accounted for.
            if (!rebuilt && !observed.Any(issue => !issue.Warning))
                throw new IOException("SolidWorks did not confirm the rebuild and reported no matching pre-existing error.");
        }
#pragma warning disable CA1031 // A cancelled or failed rebuild must still restore all settings.
        catch (Exception failure) { failed = failure; }
#pragma warning restore CA1031
        CompleteOrThrow(failed, Restore());
        _completed(findings);
    }

    /// <summary>Restores a batch the snippet left open, without rebuilding.</summary>
    /// <returns>False when it had been closed.</returns>
    internal bool Abandon()
    {
        if (!TryFinish())
            return false;
        CompleteOrThrow(null, Restore());
        return true;
    }

    internal void Abort(Exception primary)
    {
        using var phase = JobMeasurements.Phase("rebuild");
        if (TryFinish())
            CompleteOrThrow(primary, Restore());
    }

    private bool TryFinish()
    {
        if (_ownerThread != System.Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("The part batch belongs on its worker STA.");
        if (_disposed)
            return false;
        _disposed = true;
        return true;
    }

    private List<Exception> Restore()
    {
        var errors = new List<Exception>();
        for (var index = _restore.Count - 1; index >= 0; index--)
        {
            try { _restore[index](); }
#pragma warning disable CA1031 // Keep other settings' recovery independent.
            catch (Exception failure) { errors.Add(failure); }
#pragma warning restore CA1031
        }
        return errors;
    }

    private static void CompleteOrThrow(Exception? primary, List<Exception> restore)
    {
        if (restore.Count > 0)
        {
            if (primary is not null)
                restore.Insert(0, primary);
            throw new AggregateException("The batch did not restore every setting. Unrestored entries were retained in its journal.", restore);
        }
        if (primary is not null)
            ExceptionDispatchInfo.Capture(primary).Throw();
    }

    private void SetCommand(bool value)
    {
        _settings.CommandInProgress = value;
        if (_settings.CommandInProgress != value)
            throw new IOException($"CommandInProgress did not read back as {value}.");
    }

    private bool[] ReadGraphics(GraphicsTarget target) =>
        _settings.GetGraphics(_document, target)?.ToArray()
        ?? throw new IOException($"Cannot read {target} for '{_document}'.");

    private void SetGraphics(GraphicsTarget target, bool[] values)
    {
        _requireOwned();
        if (!_settings.SetGraphics(_document, target, values) ||
            _settings.GetGraphics(_document, target) is not { } actual || !actual.SequenceEqual(values))
            throw new IOException($"{target} did not read back for '{_document}'.");
    }

    private static RebuildIssue[] FindNewIssues(RebuildIssue[] baseline, RebuildIssue[] observed)
    {
        var pending = baseline.CountBy(issue => issue).ToDictionary(pair => pair.Key, pair => pair.Value);
        var findings = new List<RebuildIssue>();
        foreach (var issue in observed)
        {
            if (pending.TryGetValue(issue, out var prior) && prior > 0)
                pending[issue] = prior - 1;
            else
                findings.Add(issue);
        }
        return [.. findings];
    }

    private static RebuildIssue[] ReadIssues(ModelDoc2 part)
    {
        var extension = part.Extension;
        try
        {
            var count = extension.GetWhatsWrongCount();
            if (count == 0)
                return [];
            object? features = null;
            try
            {
                if (!extension.GetWhatsWrong(out features, out var errors, out var warnings) ||
                    features is not Array { Rank: 1 } models || errors is not Array { Rank: 1 } codes ||
                    warnings is not Array { Rank: 1 } flags || models.Length != count || codes.Length != count || flags.Length != count)
                    throw new IOException("The rebuild diagnostics were incomplete.");
                var result = new RebuildIssue[count];
                for (var i = 0; i < count; i++)
                {
                    if (models.GetValue(models.GetLowerBound(0) + i) is not Feature feature ||
                        codes.GetValue(codes.GetLowerBound(0) + i) is not int code ||
                        flags.GetValue(flags.GetLowerBound(0) + i) is not bool warning)
                        throw new IOException("A rebuild diagnostic could not be interpreted.");
                    result[i] = new(feature.Name, feature.GetTypeName2(), code, warning);
                }
                return result;
            }
            finally
            {
                if (features is Array objects)
                    foreach (var feature in objects)
                        ComObjects.Release(feature);
                else
                    ComObjects.Release(features);
            }
        }
        finally { ComObjects.Release(extension); }
    }
}

internal sealed record RebuildIssue(string Feature, string Type, int Code, bool Warning);
