using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Journal;
using SwAgent.Host.Journal;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>
/// The Debug-only test jobs (SPEC/02 §7.3), run as <c>run {kind: "test", payload: {what, args}}</c> and
/// queued, deadlined, watched and recovered like any job, so a kill can land inside each journaled state
/// change. Each change follows the journal's pattern: write the entry, change the state, hold (a sleep
/// that checks the job's token every 50 ms), set the state back, remove the entry; a cancelled hold still
/// sets the state back. <c>what</c>:
/// <list type="bullet">
/// <item><c>readCreatedPartFlags {}</c>: read the dimension prompt preference and CommandInProgress for X3.4 proofs.</item>
/// <item><c>setPreference {kind: toggle|integer|double|string, id, value, holdMs}</c>: a user preference.</item>
/// <item><c>setGraphics {path, kind: view|featureTree|featureTreeWindow, holdMs}</c>: a graphics or FeatureManager update setting of an open document, turned off.</item>
/// <item><c>setCommandInProgress {holdMs}</c>: <c>CommandInProgress</c>, set true.</item>
/// <item><c>messageBox {text}</c>: <c>SendMsgToUser2</c> on the STA thread, so the call is held by a dialog until someone answers it.</item>
/// <item><c>busyCall {path}</c>: <c>ForceRebuild3</c> on an open document, a long SolidWorks call.</item>
/// </list>
/// STA thread only.
/// </summary>
internal static class TestJobs
{
    /// <summary>The name used in argument errors.</summary>
    public const string Name = "test_job";

    /// <summary>The longest hold a test job accepts.</summary>
    public const int MaxHoldMs = 600_000;

    /// <summary>How often a hold looks at the job's token.</summary>
    internal const int HoldCheckMs = 50;

    /// <summary>Runs a test job.</summary>
    /// <param name="payload">The run's payload: <c>{what, args}</c>.</param>
    /// <param name="settings">The attached SolidWorks' settings calls.</param>
    /// <param name="journal">The attached instance's journal.</param>
    /// <param name="cancel">The job's cancellation.</param>
    /// <returns>The result: <c>summary</c> and what was read.</returns>
    /// <exception cref="KitArgumentException">The arguments are not valid (the job's <c>invalid_argument</c>).</exception>
    public static JsonObject Run(JsonElement payload, ISolidWorksSettings settings, WorkerJournal journal, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(journal);
        var top = new Payload(payload, Name);
        var what = top.RequiredString("what");
        var argsElement = top.OptionalObject("args") ?? EmptyObject();
        top.RejectUnknown();
        var args = new Payload(argsElement, $"{Name} {what}");
        return what switch
        {
            "readCreatedPartFlags" => ReadCreatedPartFlags(args, settings),
            "setPreference" => SetPreference(args, settings, journal, cancel),
            "setDimensionFixturePreference" => SetDimensionFixturePreference(args, settings),
            "setGraphics" => SetGraphics(args, settings, journal, cancel),
            "setCommandInProgress" => SetCommandInProgress(args, settings, journal, cancel),
            "messageBox" => MessageBox(args, settings),
            "busyCall" => BusyCall(args, settings),
            _ => throw Bad($"{Name}: unknown test job '{what}' (readCreatedPartFlags, setPreference, setDimensionFixturePreference, setGraphics, setCommandInProgress, messageBox, busyCall).", "what"),
        };
    }

    private static JsonObject ReadCreatedPartFlags(Payload args, ISolidWorksSettings settings)
    {
        args.RejectUnknown();
        return new JsonObject
        {
            ["summary"] = "Read the dimension prompt preference and CommandInProgress.",
            ["prompt"] = settings.GetPreference(PreferenceType.Toggle, (int)swUserPreferenceToggle_e.swInputDimValOnCreate).GetBoolean(),
            ["batch"] = settings.CommandInProgress,
        };
    }

    // The disposable fixture driver owns this setting across worker replacement and restores it on exit.
    // Keep it independent of the production journal whose replay the fixture exercises.
    private static JsonObject SetDimensionFixturePreference(Payload args, ISolidWorksSettings settings)
    {
        var value = args.RequiredValue("value");
        args.RejectUnknown();
        const PreferenceType type = PreferenceType.Toggle;
        const int id = (int)swUserPreferenceToggle_e.swInputDimValOnCreate;
        if (!PreferenceEntry.IsValueOf(type, value))
            throw Bad("setDimensionFixturePreference requires a boolean value.", "value");
        settings.SetPreference(type, id, value);
        var observed = settings.GetPreference(type, id);
        if (!PreferenceEntry.SameValue(type, observed, value))
            throw new InvalidOperationException("SolidWorks did not apply the disposable dimension-prompt fixture setting.");
        return new JsonObject { ["summary"] = "Set the disposable dimension-prompt fixture preference.",
            ["now"] = JsonNode.Parse(observed.GetRawText()) };
    }

    private static JsonObject SetPreference(Payload args, ISolidWorksSettings settings, WorkerJournal journal, CancellationToken cancel)
    {
        var type = args.OptionalChoice("kind", "", "toggle", "integer", "double", "string") switch
        {
            "toggle" => PreferenceType.Toggle,
            "integer" => PreferenceType.IntegerValue,
            "double" => PreferenceType.DoubleValue,
            "string" => PreferenceType.StringValue,
            _ => throw Bad($"{Name} setPreference: 'kind' is required (toggle, integer, double or string).", "kind"),
        };
        var id = args.RequiredInt("id", 0, int.MaxValue);
        var value = args.RequiredValue("value");
        var holdMs = args.OptionalInt("holdMs", 0, 0, MaxHoldMs);
        args.RejectUnknown();
        if (!PreferenceEntry.IsValueOf(type, value))
            throw Bad($"{Name} setPreference: 'value' {value.GetRawText()} is not a {type} value.", "value");

        var old = settings.GetPreference(type, id);
        var entry = journal.BeforePreference(type, id, old);
        Change(() => settings.SetPreference(type, id, value), holdMs, () =>
        {
            // The entry is the only record of the user's value: it goes only once the value reads back (SPEC/02 §7.2).
            settings.SetPreference(type, id, old);
            var now = settings.GetPreference(type, id);
            if (!PreferenceEntry.SameValue(type, now, old))
                throw new InvalidOperationException($"{type} preference {id} reads {now.GetRawText()} after it was set back to {old.GetRawText()}; its journal entry is kept for the replay.");
            journal.Restored(entry);
        }, cancel);
        return new JsonObject
        {
            ["summary"] = $"{type} preference {id} set to {value.GetRawText()} for {holdMs} ms, then back to {old.GetRawText()}",
            ["old"] = JsonNode.Parse(old.GetRawText()),
            ["now"] = JsonNode.Parse(settings.GetPreference(type, id).GetRawText()),
        };
    }

    private static JsonObject SetGraphics(Payload args, ISolidWorksSettings settings, WorkerJournal journal, CancellationToken cancel)
    {
        var path = args.RequiredString("path");
        var target = args.OptionalChoice("kind", "", "view", "featureTree", "featureTreeWindow") switch
        {
            "view" => GraphicsTarget.View,
            "featureTree" => GraphicsTarget.FeatureTree,
            "featureTreeWindow" => GraphicsTarget.FeatureTreeWindow,
            _ => throw Bad($"{Name} setGraphics: 'kind' is required (view, featureTree or featureTreeWindow).", "kind"),
        };
        var holdMs = args.OptionalInt("holdMs", 0, 0, MaxHoldMs);
        args.RejectUnknown();
        var doc = settings.FindDocument(path) ?? throw Bad($"{Name} setGraphics: '{path}' is not open in the attached SolidWorks.", "path");
        var old = settings.GetGraphics(doc, target) ?? throw Bad($"{Name} setGraphics: '{path}' is not open in the attached SolidWorks.", "path");
        if (old.Count == 0)
            throw Bad($"{Name} setGraphics: '{path}' has no model view.", "path");

        var entry = journal.BeforeGraphics(doc, target, old);
        Change(() => settings.SetGraphics(doc, target, [.. old.Select(_ => false)]), holdMs, () =>
        {
            settings.SetGraphics(doc, target, old);
            journal.Restored(entry);
        }, cancel);
        var values = new JsonArray();
        foreach (var value in old)
            values.Add(value);
        return new JsonObject
        {
            ["summary"] = $"{target} updates of {Path.GetFileName(doc)} off for {holdMs} ms, then back",
            ["old"] = values,
        };
    }

    private static JsonObject SetCommandInProgress(Payload args, ISolidWorksSettings settings, WorkerJournal journal, CancellationToken cancel)
    {
        var holdMs = args.OptionalInt("holdMs", 0, 0, MaxHoldMs);
        args.RejectUnknown();
        var old = settings.CommandInProgress;
        var entry = journal.BeforeCommandInProgress(old);
        // SolidWorks counts the flag (SPEC/12): set only while it is off, and give back only that.
        Change(() =>
        {
            if (!old)
                settings.CommandInProgress = true;
        }, holdMs, () =>
        {
            if (!old && settings.CommandInProgress)
                settings.CommandInProgress = false;
            journal.Restored(entry);
        }, cancel);
        return new JsonObject
        {
            ["summary"] = $"CommandInProgress set for {holdMs} ms, then back to {old}",
            ["old"] = old,
        };
    }

    private static JsonObject MessageBox(Payload args, ISolidWorksSettings settings)
    {
        var text = args.RequiredString("text");
        args.RejectUnknown();
        var clock = Stopwatch.StartNew();
        var answer = settings.ShowMessage(text);
        return new JsonObject
        {
            ["summary"] = string.Create(CultureInfo.InvariantCulture, $"the box was answered after {clock.Elapsed.TotalSeconds:0.0} s"),
            ["result"] = answer,
        };
    }

    private static JsonObject BusyCall(Payload args, ISolidWorksSettings settings)
    {
        var path = args.RequiredString("path");
        args.RejectUnknown();
        var doc = settings.FindDocument(path) ?? throw Bad($"{Name} busyCall: '{path}' is not open in the attached SolidWorks (open it first).", "path");
        var clock = Stopwatch.StartNew();
        settings.Rebuild(doc);
        return new JsonObject
        {
            ["summary"] = string.Create(CultureInfo.InvariantCulture, $"{Path.GetFileName(doc)} rebuilt in {clock.Elapsed.TotalSeconds:0.0} s"),
            ["ms"] = clock.ElapsedMilliseconds,
        };
    }

    /// <summary>
    /// The pattern of every change: change, hold, and set back (also when the change or the hold failed
    /// or was cancelled; the entry, written before, covers a kill anywhere in between). A failure to set
    /// back is thrown and the entry stays for replay; otherwise the change's or hold's own failure is.
    /// </summary>
    internal static void Change(Action change, int holdMs, Action setBack, CancellationToken cancel)
    {
        ExceptionDispatchInfo? failure = null;
        try
        {
            change();
            Hold(holdMs, cancel);
        }
#pragma warning disable CA1031 // Kept and thrown again once the state is set back.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            failure = ExceptionDispatchInfo.Capture(ex);
        }
        setBack();
        failure?.Throw();
    }

    /// <summary>Holds the STA thread for <paramref name="ms"/>, looking at the token every 50 ms.</summary>
    internal static void Hold(int ms, CancellationToken cancel)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            var left = ms - clock.ElapsedMilliseconds;
            if (left <= 0)
                return;
            cancel.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(Math.Min(HoldCheckMs, left)));
        }
    }

    // The argument's name goes in a variable: the analyzer takes a literal for a parameter of this method.
    private static KitArgumentException Bad(string message, string argument) => new(message, argument);

    private static JsonElement EmptyObject()
    {
        using var document = JsonDocument.Parse("{}");
        return document.RootElement.Clone();
    }
}
