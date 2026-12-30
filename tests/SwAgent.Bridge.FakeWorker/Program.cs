using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Safety;
using SwAgent.Host.Jobs;

namespace SwAgent.FakeWorker;

/// <summary>
/// The fake worker. Takes <c>--pipe &lt;name&gt;</c> and <c>--slot &lt;id&gt;</c> as the real one does (without
/// <c>--slot</c>, or with one that is not a slot, it exits 2 as the real one does), ignores the forwarded test
/// switches (except <c>--test-crash-at-start</c>, which exits 70 as the real worker does), and these:
/// <list type="bullet">
/// <item><c>--fake-starts &lt;file&gt;</c>: append a line per start, its pid and, when the bridge passed
/// <c>--recovering</c>, the word <c>recovering</c>, and with <c>--recovering-instance</c>, <c>instance=&lt;value&gt;</c>
/// (tests count starts and read how each was started).</item>
/// <item><c>--fake-exit &lt;code&gt;</c>: exit at once with that code.</item>
/// <item><c>--fake-no-ready</c>: connect, never send ready.</item>
/// <item><c>--fake-silent-when-recovering</c>: when started with <c>--recovering</c>, connect and send nothing (no recovery stages, no ready).</item>
/// <item><c>--fake-recovery &lt;stages&gt;</c>: before ready, send recovery stages, comma-separated
/// <c>stage:ms</c> (waiting, replaying, left_open, done), each held for ms; <c>waiting=&lt;title&gt;</c>
/// names a dialog replay holds for, <c>done=&lt;text&gt;</c> and <c>left_open=&lt;text&gt;</c> carry a report;
/// <c>left_open_dialog=&lt;title&gt;</c> is left_open because that dialog stayed up with nothing to replay;
/// <c>crash</c> exits with code 3 there.</item>
/// <item><c>--fake-after-ready &lt;stages&gt;</c>: the same, sent after ready (a replay at a later attach).</item>
/// <item><c>--fake-attached &lt;pid&gt;</c>: report an attached SolidWorks with that pid.</item>
/// <item><c>--fake-attach-when &lt;file&gt;</c>: no SolidWorks until that file exists, then the one it names
/// (<c>pid|start</c>) is attached, as a SolidWorks that has finished loading. Started with <c>/b</c> alone, as the
/// study slot starts SolidWorks, the program only stays: the stand-in for it.</item>
/// <item><c>--fake-document-refusal &lt;message&gt;</c>: use this reason for document write preflight failures.</item>
/// <item><c>--fake-ignore-cancel</c>: jobs ignore cancel.</item>
/// <item><c>--fake-agent-write drawing-holder</c>: every agent preflight is refused as for a part an open drawing shows.</item>
/// <item><c>--fake-hang-extension</c>: an extension's own job waits, as with <c>holdoff</c>.</item>
/// <item><c>--fake-loaded-restore</c>: restores a native batch of closed parts in place under a loaded assembly.</item>
/// <item><c>--fake-hang-write backup|acting|verifying|exit-on-cancel|checkpoint|recovery</c>: <c>checkpoint</c> stalls a
/// document checkpoint; a negotiated write act (at acting, also an owned
/// cleanup act and a paired write) stays at that stage for two minutes, or waits at acting for the cancel and then exits the
/// process; <c>recovery</c> holds a recovery until it is cancelled.</item>
/// <item><c>--fake-ignore-shutdown</c>: neither shutdown nor a closed pipe ends it (it ends when killed).</item>
/// <item><c>--fake-shutdown-job-wait &lt;ms&gt;</c>: as the real worker (<c>WorkerHost.ShutdownJobWait</c>), a shutdown or a
/// closed pipe cancels the running job and waits for it at most this long, then the worker exits 0 by itself, with the
/// job or without it (with <c>--fake-ignore-cancel</c>, a job stuck in a call: it is left behind).</item>
/// <item><c>--fake-heartbeats &lt;n&gt;</c>: each job sends only its first n heartbeats (a worker whose heartbeats stop).</item>
/// <item><c>--fake-exit-after-ready &lt;ms&gt;</c>: exit with code 9 that long after ready (an idle crash).</item>
/// <item><c>--fake-no-connect</c>: never connect to the pipe; sleep until killed.</item>
/// <item><c>--fake-instances &lt;pid,…&gt;</c>: the SolidWorks it "sees" (all started 2026-11-18 08:00 UTC), reported in
/// <c>instances</c>; <c>--fake-unusable &lt;pid&gt;</c> reports one of them still starting.</item>
/// <item><c>--fake-instances-every &lt;ms&gt;</c>: the <c>instances</c> report again at that interval (a scan that saw a change).</item>
/// <item><c>--fake-ready-delay &lt;ms&gt;</c>: with <c>--fake-attached</c>, the <c>ready</c> that follows the <c>state</c> comes this much later.</item>
/// <item><c>--fake-direct-switch</c>: a switch to another instance posts the new one's <c>state</c> with no
/// <c>NoSolidWorks</c> between (Attached to Attached), so the bridge alone must drop the documents of the one before.</item>
/// <item><c>--fake-refuse-switch</c>: every <c>selection</c> that would switch the attached instance is refused.</item>
/// <item><c>--fake-private-bytes &lt;n&gt;</c>: a <c>status</c> every 200 ms carrying these private bytes (the recycle input);
/// with <c>--fake-private-bytes-first-only</c>, only the first start (no line in the starts file before its own) reports them.</item>
/// <item><c>--fake-slow-exit &lt;ms&gt;</c>: a shutdown or a closed pipe ends it only after this long.</item>
/// <item><c>--fake-stray-selection-results</c>: before each <c>selectionResult</c>, an answer nobody asked for: applied, with a
/// <c>seq</c> no selection had (0, the start's own), as an extra answer from a confused worker would be.</item>
/// <item><c>--fake-skip-selection-result &lt;n&gt;</c>: the n-th <c>selection</c> message (from 1) is applied but never answered.</item>
/// <item><c>--fake-answer-late &lt;n&gt;</c>: the n-th <c>selection</c> message's answer is sent only after the next one's (answers out of seq order).</item>
/// <item><c>--fake-refuse-allowed-only</c>: a <c>selection</c> with an allow list is refused at once, as a Release worker refuses it.</item>
/// <item><c>--fake-no-com-call</c>: heartbeats carry no <c>inComCallSince</c> (a job working outside COM).</item>
/// <item><c>--fake-not-running</c>: every job is answered <c>sw_not_running</c>, as a worker with no SolidWorks answers.</item>
/// <item><c>--fake-elevated &lt;pid&gt;</c>: one of the instances it sees is unreachable at another elevation (<c>elevation-mismatch</c>).</item>
/// </list>
/// A <c>selection</c> (on the command line or as a message) is applied as the real worker applies it between jobs:
/// a pin attaches to the pinned instance (none while it is unusable); no pin ranks the first instance it sees that
/// the exclusions and the allow list admit; each message gets a <c>selectionResult</c> with its <c>seq</c>. The starts file line also
/// records <c>slot=&lt;id&gt;</c>, and <c>selection=&lt;json&gt;</c> when the bridge passed <c>--selection</c>.
/// Like the real worker it sends Phase B's messages (SPEC/02 §4.1), which the bridge must take without
/// breaking: an <c>instances</c> report after ready, and while a job runs a <c>heartbeat</c> every 100 ms
/// and a <c>progress</c> line.
/// Jobs: <c>test_sleep {seconds}</c> sleeps; <c>sw_feature_tree {file}</c> returns rows (<c>file</c>
/// containing "big": 2,000 long rows, uncut); <c>sw_references {file}</c> opens for the ms in the file
/// name (<c>open-&lt;ms&gt;</c>) with opening-document phases; queries run <c>code</c>: <c>hang</c>,
/// <c>sleep:&lt;ms&gt;</c>, <c>crash</c>, <c>overflow</c> (exits 0xC00000FD), <c>fault</c> (<c>sw_faulted</c>), <c>fault-in-preflight</c> (<c>preflight_failed</c> with the server-fault finding), <c>fault-caught</c> (a value with the caught-fault finding), else
/// <c>[1,2,3]</c>.
/// </summary>
internal static class Program
{
    private static readonly Lock Gate = new();
    private static readonly string[] ReferenceColumns = ["path", "type", "exists"];
    private static readonly string[] FeatureColumns = ["name", "type", "suppressed", "error"];
    private static readonly int[] QueryValue = [1, 2, 3];
    private static DateTimeOffset _started = new(2026, 11, 18, 8, 0, 0, TimeSpan.Zero);
    private static FramedChannel? _channel;
    private static NamedPipeClientStream? _stream;
    private static (JobId Id, CancellationTokenSource Cancel)? _job;
    private static Task? _jobTask;
    private static TaskCompletionSource? _releaseInput;
    private static int _heartbeats = int.MaxValue;
    private static bool _ignoreCancel;
    private static string? _hangWrite;
    private static int? _attached;
    private static string? _attachWhen;
    private static List<int> _seen = [];
    private static HashSet<int> _unusable = [];
    private static int? _refused;
    private static bool _refuseSwitch;
    private static bool _directSwitch;
    private static string? _workerGeneration;
    private static bool _closedStep;
    private static string? _openStepSource;
    private static string _revision = "34.0.0";
    private static readonly List<(string Capability, RevisionLimit Limit)> _knownLimits = [];
    private static IDisposable? _knownLimitTable;
    private static bool _duplicateBoundary;
    private static int _boundaryDeadlineMs = WriteBoundaryRequest.DefaultDeadlineMs;
    private static int? _exitInBoundaryMs;
    private static readonly WriteBoundaryBroker Boundaries = new();
    private static bool _wrongApproval;
    private static bool _stopAfterActing;
    private static bool _packageDryRun;
    private static bool _packagedStepExport;
    private static bool _closedStepPreferences;
    private static bool _nativeClosedPart;
    private static string? _documentRefusal;
    private static bool _livePartEdit;
    private static bool _pairedEdit;
    private static bool _loadedRestore;
    private static bool _loadedChildEdit;
    private static string? _loadedBackups;
    private static string? _loadedReceipt;
    private static bool _livePartUndoUnavailable;
    private static bool _livePartSave;
    private static bool _createdPartWrite;
    private static bool _createdDocumentTypesWrite;
    private static bool _firstSaveWrite;
    private static bool _fakeLiveDirty;
    private static bool _packagedNativeClosedPart;
    private static bool _packagedNativeFeature;
    private static bool _wrongPackagedReceipt;
    private static bool _packageDryRunWrites;
    private static bool _packageDryRunUnsealed;
    private static bool _packageDryRunVerifiedCancelled;
    private static bool _observedRead;
    private static bool _verifyFailure;
    private static bool _verifyCrash;
    private static bool _stepRestore;
    private static string? _captureMode;
    private static bool _largeReceipts;
    private static int _captureRecoveryAttempts;
    private static string? _studyVariantMode;
    private static readonly string[] CapturedPartLeaves = ["captured-first.sldprt", "captured-second.sldprt"];
    private static readonly string[] AliasedPartLeaves = ["captured-first.sldprt", "CAPTURED-FIRST.SLDPRT"];
    private static string? _stepRecovery;
    private static int _stepRecoveryAttempts;
    private static string? _agentWriteMode;
    private static string? _unrestrictedMode;
    private static int _ruleRefusals;
    private static string? _agentBackups;
    private static string? _cleanupOrigins;
    private static readonly Dictionary<string, (AgentDocumentArtifact Artifact, double? Milliseconds)> BudgetArtifacts =
        new(StringComparer.Ordinal);
    private static bool _qualifiedPartWrite;
    private static long _privateBytes;
    private static SelectionMessage _selection = SelectionMessage.None;
    private static bool _ignoreShutdown;
    private static bool _supportsJobClock;
    private static BridgeJobClock? _bridgeJobClock;
    private static JobClockMessage? _latestClock;
    private static bool _straySelectionResults;
    private static int _skipSelectionResult;
    private static int _selectionsSeen;
    private static int _answerLate;
    private static SelectionResultMessage? _lateAnswer;
    private static bool _refuseAllowedOnly;
    private static bool _noComCall;
    private static bool _notRunning;
    private static bool _holdServiceRead;
    private static bool _hangExtension;
    private static bool _largeServiceRead;
    private static int? _elevated;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int MessageBoxW(nint owner, string text, string caption, uint type);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int ShowWindow(nint window, int command);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint CreateWindowExW(uint extended, string className, string title, uint style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint parameter);

    private static int Main(string[] args)
    {
        if (args is ["/b"])
        {
            // The stand-in for the study slot's SolidWorks. With question.txt beside it, it asks that as it starts, and
            // nobody answers: its start never ends.
            var question = Path.Combine(AppContext.BaseDirectory, "question.txt");
            if (File.Exists(question))
                _ = MessageBoxW(0, File.ReadAllText(question), "SOLIDWORKS", 4 /* Yes, No */);
            // question-later.txt: once it appears, a main window is shown and asks it, as a started SolidWorks would.
            var later = Path.Combine(AppContext.BaseDirectory, "question-later.txt");
            while (!File.Exists(later))
                Thread.Sleep(50);
            var frame = CreateWindowExW(0, "STATIC", "SOLIDWORKS", 0x10CF0000 /* overlapped, visible */, 0, 0, 400, 300, 0, 0, 0, 0);
            _ = ShowWindow(frame, 5); // the first such call follows the start-up's "hidden"
            _ = ShowWindow(frame, 5);
            _ = MessageBoxW(frame, "Save the changes?", "SOLIDWORKS", 4);
            Thread.Sleep(Timeout.Infinite);
            return 0;
        }

        if (args is ["--fake-extension", var mode])
            return FakeExtension.Run(mode);

        string? pipe = null;
        string? starts = null;
        int? exit = null;
        var noReady = false;
        var silentWhenRecovering = false;
        string? recovery = null;
        int? attached = null;
        string? exitWhile = null;
        (int Pid, int Milliseconds)? attachLater = null;
        var ignoreShutdown = false;
        int? exitAfterReady = null;
        var noConnect = false;
        var recovering = false;
        string? recoveringInstance = null;
        string? afterReady = null;
        string? slot = null;
        string? selectionArg = null;
        var slowExit = 0;
        var firstOnly = false;
        var instancesEvery = 0;
        var readyDelay = 0;
        int? shutdownJobWait = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--pipe": pipe = args[++i]; break;
                case "--fake-starts": starts = args[++i]; break;
                case "--fake-exit": exit = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--test-crash-at-start": exit ??= 70; break;
                case "--fake-no-ready": noReady = true; break;
                case "--fake-silent-when-recovering": silentWhenRecovering = true; break;
                case "--fake-recovery": recovery = args[++i]; break;
                case "--fake-attach-when": _attachWhen = args[++i]; break;
                case "--fake-exit-while": exitWhile = args[++i]; break;
                case "--fake-attached": attached = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--fake-attached-started": _started = DateTimeOffset.ParseExact(args[++i], "O", CultureInfo.InvariantCulture); break;
                case "--fake-document-refusal": _documentRefusal = args[++i]; break;
                case "--fake-agent-write":
                    _agentWriteMode = args[++i];
                    _supportsJobClock = true;
                    break;
                case "--fake-unrestricted": _unrestrictedMode = args[++i]; break;
                case "--fake-agent-backups": _agentBackups = args[++i]; break;
                case "--fake-agent-cleanup-origins": _cleanupOrigins = args[++i]; break;
                case "--fake-qualified-part-write": _qualifiedPartWrite = true; break;
                case "--fake-live-part-edit": _livePartEdit = true; break;
                case "--fake-paired-edit": _pairedEdit = true; break;
                case "--fake-loaded-restore": _loadedRestore = _nativeClosedPart = true; break;
                case "--fake-loaded-child-edit": _livePartEdit = _loadedChildEdit = true; break;
                case "--fake-loaded-backups": _loadedBackups = args[++i]; break;
                case "--fake-loaded-receipt": _loadedReceipt = args[++i]; break;
                case "--fake-live-part-undo-unavailable": _livePartUndoUnavailable = true; break;
                case "--fake-explicit-open-save": _livePartEdit = _livePartSave = _fakeLiveDirty = true; break;
                case "--fake-created-part-write": _createdPartWrite = true; break;
                case "--fake-created-document-types-write": _createdDocumentTypesWrite = true; break;
                case "--fake-first-save-write": _firstSaveWrite = true; break;
                case "--fake-attach-later":
                    attachLater = (int.Parse(args[++i], CultureInfo.InvariantCulture), int.Parse(args[++i], CultureInfo.InvariantCulture));
                    break;
                case "--fake-study-capture": _captureMode = args[++i]; break;
                case "--fake-large-receipts": _largeReceipts = true; break;
                case "--fake-study-variant": _studyVariantMode = args[++i]; break;
                case "--fake-closed-step": _closedStep = true; break;
                case "--fake-open-step-source": _openStepSource = args[++i]; break;
                case "--fake-revision": _revision = args[++i]; break;
                case "--fake-known-limit":
                    // capability@revision: decide this worker from the shipped table plus that recorded failure, as the bridge
                    // under test does with StepRevisionQualification.UseTableForTests.
                    var known = args[++i].Split('@', 2);
                    _knownLimits.Add((known[0], new RevisionLimit(known[1], "Test limit: the fixture's recorded failure.",
                        "https://github.com/M0ooBot/SW-Agent/blob/main/docs/spikes/sp11-standard-routes.md")));
                    _knownLimitTable?.Dispose();
                    _knownLimitTable = StepRevisionQualification.UseTableForTests(StepRevisionQualification.WithKnownLimitsForTests(_knownLimits));
                    break;
                case "--fake-duplicate-boundary": _duplicateBoundary = true; break;
                case "--fake-boundary-deadline-ms": _boundaryDeadlineMs = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--fake-exit-in-boundary": _exitInBoundaryMs = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--fake-wrong-approval": _wrongApproval = true; break;
                case "--fake-stop-after-acting": _stopAfterActing = true; break;
                case "--fake-package-dry-run": _packageDryRun = true; break;
                case "--fake-packaged-step-export": _packagedStepExport = true; break;
                case "--fake-closed-step-preferences": _closedStepPreferences = true; break;
                case "--fake-native-closed-part": _nativeClosedPart = true; break;
                case "--fake-packaged-native-closed-part": _packagedNativeClosedPart = true; break;
                case "--fake-packaged-native-feature": _packagedNativeFeature = true; break;
                case "--fake-wrong-packaged-receipt": _wrongPackagedReceipt = true; break;
                case "--fake-package-dry-run-writes": _packageDryRun = _packageDryRunWrites = true; break;
                case "--fake-package-dry-run-unsealed": _packageDryRun = _packageDryRunUnsealed = true; break;
                case "--fake-package-dry-run-cancelled": _packageDryRun = _packageDryRunVerifiedCancelled = true; break;
                case "--fake-verify-failed": _verifyFailure = true; break;
                case "--fake-observed-read": _observedRead = true; break;
                case "--fake-verify-crash": _verifyCrash = true; break;
                case "--fake-step-restore": _stepRestore = true; break;
                case "--fake-step-recover": _stepRecovery = args[++i]; break;
                case "--fake-job-clock": _supportsJobClock = true; break;
                case "--fake-ignore-cancel": _ignoreCancel = true; break;
                case "--fake-hang-write": _hangWrite = args[++i]; break;
                case "--fake-ignore-shutdown": ignoreShutdown = _ignoreShutdown = true; break;
                case "--fake-exit-after-ready": exitAfterReady = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--fake-no-connect": noConnect = true; break;
                case "--recovering": recovering = true; break;
                case "--recovering-instance": recoveringInstance = args[++i]; break;
                case "--fake-after-ready": afterReady = args[++i]; break;
                case "--slot": slot = args[++i]; break;
                case "--selection": selectionArg = args[++i]; break;
                case "--fake-instances": _seen = [.. args[++i].Split(',').Select(p => int.Parse(p, CultureInfo.InvariantCulture))]; break;
                case "--fake-unusable": _unusable = [.. args[++i].Split(',').Select(p => int.Parse(p, CultureInfo.InvariantCulture))]; break;
                case "--fake-refused": _refused = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--fake-refuse-switch": _refuseSwitch = true; break;
                case "--fake-direct-switch": _directSwitch = true; break;
                case "--fake-private-bytes": _privateBytes = long.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--fake-slow-exit": slowExit = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--fake-private-bytes-first-only": firstOnly = true; break;
                case "--fake-instances-every": instancesEvery = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--fake-ready-delay": readyDelay = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--fake-stray-selection-results": _straySelectionResults = true; break;
                case "--fake-skip-selection-result": _skipSelectionResult = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--fake-answer-late": _answerLate = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--fake-refuse-allowed-only": _refuseAllowedOnly = true; break;
                case "--fake-no-com-call": _noComCall = true; break;
                case "--fake-not-running": _notRunning = true; break;
                case "--fake-hold-service-read": _holdServiceRead = true; break;
                case "--fake-hang-extension": _hangExtension = true; break;
                case "--fake-large-service-read": _largeServiceRead = true; break;
                case "--fake-elevated": _elevated = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--fake-shutdown-job-wait": shutdownJobWait = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--fake-heartbeats": _heartbeats = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--instance" or "--sw-pid" or "--test-delay-open" or "--test-delay-work": i++; break;
                default: break;
            }
        }
        if (recovering && silentWhenRecovering)
        {
            // A recovering worker whose process is slow to say anything: it connects, then says nothing.
            noReady = true;
            recovery = null;
        }
        if (selectionArg is not null)
            _selection = SelectionMessage.FromCommandLine(selectionArg);
        if (_captureMode == "verify-loss" && starts is not null && StartsBefore(starts))
            _captureMode = "recovery-only";
        if (firstOnly && starts is not null && StartsBefore(starts))
            _privateBytes = 0; // a later start: lean
        if (starts is not null)
            AppendStart(starts, recovering, recoveringInstance, selectionArg, slot);
        if (exitWhile is not null && File.Exists(exitWhile))
            return 3;
        _attached = attached;
        if (attached is { } given && !_seen.Contains(given))
            _seen.Insert(0, given);
        if (_selection.Pinned is { } pinnedAtStart)
            _attached = _seen.Contains(pinnedAtStart.Pid) && !_unusable.Contains(pinnedAtStart.Pid) && pinnedAtStart.Pid != _refused ? pinnedAtStart.Pid : null;
        else if (_attached is { } current && !Admits(current))
            _attached = Rank();
        if (exit is { } code)
            return code;
        if (pipe is null || !SlotId.TryParse(slot, out _))
            return 2;
        if (noConnect)
        {
            Thread.Sleep(Timeout.Infinite);
            return 0;
        }

        using var stream = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        stream.Connect(10_000);
        _channel = new FramedChannel(stream, leaveOpen: true);
        _stream = stream;
        _workerGeneration = pipe;

        if (SendStages(recovery))
            return 3;

        if (!noReady)
        {
            lock (Gate)
            {
                // As the real worker: the state that names the instance, then ready (SPEC/02 §4.1 as built).
                if (_attached is { } pid)
                {
                    Send(new StateMessage(ConnectionState.Attached, pid, _started, _revision));
                    if (readyDelay > 0)
                        Thread.Sleep(readyDelay);
                }
                var capabilities = new List<string>();
                if (_closedStep)
                    capabilities.Add(WriteCapabilities.ClosedStep);
                if (_captureMode is not null)
                {
                    if (_captureMode != "recovery-only")
                        capabilities.Add(StudyCaptureActRequest.Capability);
                    capabilities.Add(StudyCaptureRecoveryRequest.Capability);
                }
                if (_studyVariantMode is not null)
                {
                    capabilities.Add(StudyVariantRequest.Capability);
                    capabilities.Add(StudyVariantRequest.RecoveryCapability);
                }
                if (_openStepSource is not (null or "legacy"))
                    capabilities.Add(WriteCapabilities.OpenStepSource);
                if (_stepRestore || _closedStep || _nativeClosedPart)
                    capabilities.Add(WriteCapabilities.ClosedStepRestore);
                if (_stepRecovery is not null || _closedStep || _nativeClosedPart)
                    capabilities.Add(WriteCapabilities.ClosedStepRecovery);
                if (_packageDryRun)
                    capabilities.Add(WriteCapabilities.PackageStepDryRun);
                if (_packagedStepExport)
                    capabilities.Add(WriteCapabilities.PackagedStepExport);
                if (_closedStepPreferences)
                    capabilities.Add(WriteCapabilities.ClosedStepPreferences);
                if (_nativeClosedPart)
                    capabilities.Add(WriteCapabilities.NativeClosedPart);
                if (_packagedNativeClosedPart)
                    capabilities.Add(WriteCapabilities.PackagedNativeClosedPart);
                if (_packagedNativeFeature)
                    capabilities.Add(WriteCapabilities.PackagedNativeFeature);
                if (_packagedStepExport || _packagedNativeClosedPart || _packagedNativeFeature)
                    capabilities.Add(WriteCapabilities.ScopedFileScripts);
                if (_unrestrictedMode is not null)
            {
                capabilities.Add(AgentWriteRequest.Capability);
                if (_unrestrictedMode != "no-capability")
                    capabilities.Add(UnrestrictedSnippetRequest.Capability);
            }
            if (_agentWriteMode is not null)
                {
                    capabilities.Add(AgentWriteRequest.Capability);
                    if (_agentWriteMode != "without-document-tools")
                        capabilities.Add(AgentDocumentTools.Capability);
                    if (_agentWriteMode is "disk-backup-edit" or "disk-backup-edit-checkpoint" or "disk-backup-edit-open")
                        capabilities.Add(AgentDiskRestoreRequest.Capability);
                    if (_agentWriteMode is "observed-write" or "observed-drift")
                        capabilities.Add(AgentWriteRequest.StatePreconditionCapability);
                    if (_agentWriteMode is "in-memory-edit-features" or "live-assembly-features" or "lost-batch-intent")
                    {
                        capabilities.Add(AgentWriteRequest.CreatedPartBatchCapability);
                        capabilities.Add(AgentWriteRequest.CreatedPartPreferencesCapability);
                    }
                    if (_agentWriteMode is "live-assembly-features" or "assembly-loaded-part" or "assembly-copy-failed" ||
                    _agentWriteMode?.StartsWith("assembly-restamped", StringComparison.Ordinal) == true)
                        capabilities.Add(AgentWritePlan.LiveAssemblyEdit);
                    if (_agentWriteMode == "owned-budget")
                        capabilities.Add(AgentWritePlan.FirstSaveSet);
                    if (_agentWriteMode == "equation-curves")
                        capabilities.AddRange([AgentWritePlan.CreateAssemblyCapability, AgentWritePlan.FirstSaveSet,
                            AgentWritePlan.LiveAssemblyEdit, AgentWritePlan.FirstSaveSetEquationCurves, AgentWritePlan.LiveAssemblyEditEquationCurves]);
                }
                capabilities.Add(WriteCapabilities.DocumentWriteInspection);
                if (_observedRead)
                    capabilities.Add(ReadVerifications.ObservedReadCapability);
                if (_livePartEdit)
                    capabilities.Add(LivePartWriteScope.Capability);
                if (_loadedChildEdit)
                    capabilities.Add(LivePartWriteScope.LoadedChildCapability);
                if (_pairedEdit)
                    capabilities.Add(PairedStandaloneScope.Capability);
                if (_loadedRestore)
                    capabilities.AddRange([WriteCapabilities.NativeClosedPartBatch, WriteCapabilities.LoadedAssemblyRestore]);
                if (_livePartSave)
                    capabilities.Add(LivePartWriteScope.SaveCapability);
                if (_createdPartWrite)
                    capabilities.Add(CreatedPartWriteScope.Capability);
                if (_qualifiedPartWrite)
                    capabilities.Add(CreatedPartWriteScope.QualifiedPartCapability);
                if (_createdDocumentTypesWrite)
                    capabilities.Add(CreatedPartWriteScope.OtherTypesCapability);
                if (_firstSaveWrite)
                    capabilities.Add(FirstSaveWriteScope.Capability);
                Send(new ReadyMessage("0.1.0", _attached is null ? ConnectionState.NoSolidWorks : ConnectionState.Attached,
                    capabilities.Count == 0 ? null : capabilities) { SupportsJobClock = _supportsJobClock });
                if (_attached is not null)
                {
                    Send(new StatusMessage(1, DateTimeOffset.UtcNow, new ActiveDocumentInfo(@"C:\Work\part.SLDPRT", DocumentKind.Part, "Default"), _privateBytes));
                }
                SendInstances();
            }
            if (attachLater is { } later)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(later.Milliseconds).ConfigureAwait(false);
                    lock (Gate)
                    {
                        _attached = later.Pid;
                        Send(new StateMessage(ConnectionState.Attached, later.Pid, _started, _revision));
                        SendInstances();
                    }
                });
            }
            if (_attachWhen is { } gate)
            {
                _ = Task.Run(async () =>
                {
                    while (!File.Exists(gate))
                        await Task.Delay(50).ConfigureAwait(false);
                    var fields = File.ReadAllText(gate).Split('|');
                    lock (Gate)
                    {
                        _attached = int.Parse(fields[0], CultureInfo.InvariantCulture);
                        _started = DateTimeOffset.ParseExact(fields[1], "O", CultureInfo.InvariantCulture);
                        Send(new StateMessage(ConnectionState.Attached, _attached.Value, _started, _revision));
                        SendInstances();
                    }
                });
            }
            if (instancesEvery > 0)
            {
                _ = Task.Run(async () =>
                {
                    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(instancesEvery));
                    while (await timer.WaitForNextTickAsync().ConfigureAwait(false))
                    {
                        lock (Gate)
                            SendInstances();
                    }
                });
            }
            if (_privateBytes > 0)
            {
                _ = Task.Run(async () =>
                {
                    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
                    while (await timer.WaitForNextTickAsync().ConfigureAwait(false))
                    {
                        lock (Gate)
                            Send(_attached is null ? new StatusMessage(0, DateTimeOffset.UtcNow, PrivateBytes: _privateBytes) : new StatusMessage(1, DateTimeOffset.UtcNow, new ActiveDocumentInfo(@"C:\Work\part.SLDPRT", DocumentKind.Part, "Default"), _privateBytes));
                    }
                });
            }
            if (afterReady is not null)
            {
                _ = Task.Run(() =>
                {
                    if (SendStages(afterReady))
                        Environment.Exit(3);
                });
            }
            if (exitAfterReady is { } ms)
            {
                _ = Task.Run(() =>
                {
                    Thread.Sleep(ms);
                    Environment.Exit(9);
                });
            }
        }

        while (true)
        {
            IpcMessage? message;
            try
            {
                message = _channel.ReceiveAsync().GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is IOException or IpcProtocolException or IpcChannelFaultedException or ObjectDisposedException)
            {
                message = null;
            }
            switch (message)
            {
                case null:
                case ShutdownMessage:
                    if (shutdownJobWait is { } jobWait && !ignoreShutdown)
                    {
                        Task? running;
                        lock (Gate)
                        {
                            _job?.Cancel.Cancel();
                            running = _job is null ? null : _jobTask;
                        }
                        running?.Wait(jobWait); // then exits without it, as the real worker does
                        return 0;
                    }
                    if (!ignoreShutdown)
                    {
                        if (slowExit > 0)
                            Thread.Sleep(slowExit);
                        return 0;
                    }
                    Thread.Sleep(Timeout.Infinite);
                    return 0;
                case SelectionMessage selection:
                    lock (Gate)
                        ApplySelection(selection);
                    break;
                case RunMessage run:
                    if (run.Deadlines.FollowBridgeClock && !_supportsJobClock)
                        return 2;
                    var cancel = new CancellationTokenSource();
                    lock (Gate)
                    {
                        _job = (run.JobId, cancel);
                        _latestClock = null;
                        _bridgeJobClock = run.Deadlines.FollowBridgeClock
                            ? new BridgeJobClock(run.JobId, run.OwnedStagePlan?.InitialAllowanceMs ?? checked((int)run.Deadlines.ComputeMs),
                                TimeProvider.System)
                            : null;
                        _jobTask = Task.Run(() => RunJob(run, cancel.Token));
                    }
                    break;
                case CancelMessage c:
                    lock (Gate)
                    {
                        if (_job is { } job && job.Id == c.JobId && !_ignoreCancel)
                            job.Cancel.Cancel();
                    }
                    break;
                case JobClockMessage clock:
                    if (!_supportsJobClock)
                        return 2;
                    lock (Gate)
                    {
                        if (_job is not { } job || job.Id != clock.JobId || _bridgeJobClock is not { } bridgeClock)
                            break;
                        bridgeClock.Apply(clock);
                        _latestClock = clock;
                    }
                    var remaining = clock.EffectiveDeadline - clock.SampledAt;
                    Send(new ProgressMessage(clock.JobId, string.Create(CultureInfo.InvariantCulture,
                        $"fake clock {(clock.Paused ? "paused" : "running")} {clock.Revision} {remaining.TotalSeconds:0.000}")));
                    break;
                case HoldOffEndMessage release:
                    lock (Gate)
                    {
                        if (_job is { } job && job.Id == release.JobId)
                            _releaseInput?.TrySetResult();
                    }
                    break;
                case WriteBoundaryAck ack:
                    Boundaries.Receive(ack);
                    break;
            }
        }
    }

    /// <summary>
    /// Appends this start's line to the starts file, which the test reads while workers come and go:
    /// shared for reading, one write per line. Writers take turns: another fake's open fails while
    /// one holds the file, and is retried.
    /// </summary>
    // Sends recovery stages (see the class remarks); true when a step says to crash.
    private static bool SendStages(string? stages)
    {
        foreach (var step in (stages ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = step.Split(':');
            var name = parts[0].Split('=', 2);
            if (name[0] == "crash")
                return true;
            var stage = name[0] switch
            {
                "waiting" => RecoveryStage.Waiting,
                "replaying" => RecoveryStage.Replaying,
                "left_open" or "left_open_dialog" => RecoveryStage.LeftOpen,
                _ => RecoveryStage.Done,
            };
            var text = name.Length > 1 ? name[1] : null;
            Send(name[0] == "left_open_dialog"
                ? new RecoveryMessage(stage, DateTimeOffset.UtcNow, text, $"a SolidWorks dialog stayed up after a stopped call: the SolidWorks dialog '{text}' was still up; there was nothing to replay", LeftOpenCause.DialogStayedUp)
                : stage == RecoveryStage.Waiting
                ? new RecoveryMessage(stage, DateTimeOffset.UtcNow, text)
                : new RecoveryMessage(stage, DateTimeOffset.UtcNow, Report: stage == RecoveryStage.Replaying ? null : text));
            if (parts.Length > 1)
                Thread.Sleep(int.Parse(parts[1], CultureInfo.InvariantCulture));
        }
        return false;
    }

    // As the real worker: the pin wins (and waits while its instance is unusable); else the attached instance stays
    // while it is admitted, and otherwise the first admitted instance is ranked. Under Gate.
    private static void ApplySelection(SelectionMessage selection)
    {
        if (_refuseAllowedOnly && selection.AllowedOnly is not null)
        {
            ++_selectionsSeen;
            Answer(new SelectionResultMessage(false, "An allow list (allowedOnly) is accepted by Debug builds only.") { Seq = selection.Seq });
            return;
        }
        var next = selection.Pinned is { } pin
            ? (_seen.Contains(pin.Pid) && !_unusable.Contains(pin.Pid) && pin.Pid != _refused ? pin.Pid : null)
            : _attached is { } current && Admits(current, selection) ? current : Rank(selection);
        var answer = ++_selectionsSeen != _skipSelectionResult;
        if (answer && _straySelectionResults)
            Send(new SelectionResultMessage(true, Attached: Ref(_attached)) { Seq = 0 });
        if (next != _attached && _refuseSwitch && _attached is not null)
        {
            if (answer)
                Answer(new SelectionResultMessage(false, "fake: the attached SolidWorks still has journal entries", Ref(_attached)) { Seq = selection.Seq });
            return;
        }
        _selection = selection;
        if (next != _attached)
        {
            if (_attached is not null && !_directSwitch)
                Send(new StateMessage(ConnectionState.NoSolidWorks));
            _attached = next;
            if (next is { } pid)
                Send(new StateMessage(ConnectionState.Attached, pid, _started, _revision));
        }
        SendInstances();
        if (answer)
            Answer(new SelectionResultMessage(true, Attached: Ref(_attached)) { Seq = selection.Seq });
    }

    // Under Gate. A selectionResult, or (--fake-answer-late) held back until the next one has been sent.
    private static void Answer(SelectionResultMessage result)
    {
        if (_selectionsSeen == _answerLate)
        {
            _lateAnswer = result;
            return;
        }
        Send(result);
        if (_lateAnswer is { } late)
        {
            _lateAnswer = null;
            Send(late);
        }
    }

    private static bool Admits(int pid, SelectionMessage? selection = null)
    {
        selection ??= _selection;
        var instance = new InstanceRef(pid, _started);
        return !selection.Excluded.Contains(instance) && (selection.AllowedOnly is null || selection.AllowedOnly.Contains(instance));
    }

    private static int? Rank(SelectionMessage? selection = null)
    {
        foreach (var pid in _seen)
        {
            if (!_unusable.Contains(pid) && pid != _refused && pid != _elevated && Admits(pid, selection))
                return pid;
        }
        return null;
    }

    private static InstanceRef? Ref(int? pid) => pid is { } p ? new InstanceRef(p, _started) : null;

    // Under Gate: what it sees, the allow list applied (SPEC/02 §9.1).
    private static void SendInstances() => Send(new InstancesMessage(
        [.. _seen.Where(p => _selection.AllowedOnly is null || _selection.AllowedOnly.Contains(new InstanceRef(p, _started))).Select(p => p == _elevated
            ? new InstanceInfo(p, InRot: false, Usable: false, _started, "34.1.0.53", Reason: "elevation-mismatch", Certain: true, Title: "SOLIDWORKS Premium 2026")
            : _unusable.Contains(p)
            ? new InstanceInfo(p, InRot: true, Usable: false, _started, "34.1.0.53", Reason: "still starting", Title: "SOLIDWORKS")
            : p == _refused
            ? new InstanceInfo(p, InRot: true, Usable: false, _started, "34.1.0.53", Reason: "did not answer: RPC_E_CALL_REJECTED", Title: "SOLIDWORKS Premium 2026")
            : new InstanceInfo(p, InRot: true, Usable: true, _started, "34.1.0.53", _revision, StartupDone: true, Title: "SOLIDWORKS Premium 2026"))],
        DateTimeOffset.UtcNow));

    private static bool StartsBefore(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return stream.Length > 0;
            }
            catch (FileNotFoundException)
            {
                return false;
            }
            catch (IOException) when (attempt < 100)
            {
                Thread.Sleep(20);
            }
        }
    }

    private static void AppendStart(string path, bool recovering, string? recoveringInstance, string? selection, string? slot)
    {
        var line = System.Text.Encoding.UTF8.GetBytes(Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + (recovering ? " recovering" : "") + (recoveringInstance is null ? "" : " instance=" + recoveringInstance)
            + " slot=" + slot + (selection is null ? "" : " selection=" + selection) + "\n");
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read | FileShare.Delete);
                stream.Write(line);
                return;
            }
            catch (IOException) when (attempt < 100)
            {
                Thread.Sleep(20);
            }
        }
    }

    private static void RunJob(RunMessage run, CancellationToken cancel)
    {
        Send(new PhaseMessage(run.JobId, JobPhase.Running));
        if (run.ReportExecutionStart)
            Send(new RunStartedMessage(run.JobId));
        Send(new ProgressMessage(run.JobId, "fake worker: running"));
        using var done = new CancellationTokenSource();
        var heartbeat = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
            for (var sent = 0; sent < _heartbeats && await timer.WaitForNextTickAsync(done.Token).ConfigureAwait(false); sent++)
                Send(new HeartbeatMessage(run.JobId, _noComCall ? null : DateTimeOffset.UtcNow.AddSeconds(-3)));
        }, CancellationToken.None);
        ResultMessage result;
        try
        {
            result = _notRunning
                ? ResultMessage.Failure(run.JobId, new JobError(ErrorCode.SwNotRunning, "No SolidWorks (2024 or newer) is running."), new JobTiming(0, 0, 0, 0))
                : _hangExtension && run.Payload.TryGetProperty("extension", out var extension) && extension.ValueKind == JsonValueKind.Object
                    ? HoldOff(run, cancel)
                : run.Kind == JobKind.Query ? Query(run, cancel) : run.Kind == JobKind.Snippet && Snippet(run, cancel) is { } snippet ? snippet : Tool(run, cancel);
        }
        catch (OperationCanceledException)
        {
            result = ResultMessage.Failure(run.JobId, new JobError(ErrorCode.Cancelled, "The job was cancelled."), new JobTiming(0, 1, 0, 1));
        }
        done.Cancel();
        try
        {
            heartbeat.Wait(CancellationToken.None);
        }
        catch (AggregateException ex) when (ex.InnerExceptions.All(e => e is OperationCanceledException))
        {
            // the heartbeat stopped with the job
        }
        lock (Gate)
            _job = null;
        Send(result);
    }

    private static ResultMessage Tool(RunMessage run, CancellationToken cancel)
    {
        switch (run.Tool)
        {
            case DocumentWriteInspection.Tool:
                var document = DocumentWriteInspection.Parse(run.Payload);
                return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.PreflightFailed,
                    _documentRefusal ?? $"Inspected {document.Effect} targets: {string.Join(", ", document.Targets)}."), JobTiming.Zero);
            case PairedStandaloneScope.Tool when _pairedEdit:
                return Value(run, new { summary = "Observed two eligible parts.",
                    pairedStandalonePlan = FakePairedPlan(PairedStandaloneScope.Parse(run.Payload)).ToJson() });
            case PairedStandaloneWriteRequest.Tool when _pairedEdit:
                return FakePairedAct(run, PairedStandaloneWriteRequest.Parse(run.Payload), cancel);
            case LivePartWriteScope.Tool when _livePartEdit:
                var liveScope = LivePartWriteScope.Parse(run.Payload);
                var disk = new WriteFileState(new(1, 1, 1), 100, new string('a', 64));
                var live = new WriteFileState(new(1, 2, 3), 110, new string('b', 64));
                var currentMetres = liveScope.Edit.SaveToCurrentPath || _fakeLiveDirty ? 0.022 : 0.020;
                var loadedParent = _loadedChildEdit ? new LivePartLoadedParent(@"C:\models\parent.SLDASM",
                    disk with { Identity = new(1, 1, 4) }, disk.Sha256, 55, live.Sha256, @"C:\models\sibling.SLDPRT",
                    disk with { Identity = new(1, 1, 5) }, live.Sha256, 100, .030,
                    SaveFlagClear: liveScope.PriorChangeId is null &&
                        _loadedReceipt is ("clear" or "false-before" or "missing-dirtied" or "wrong-dirtied")) : null;
                var livePlan = liveScope.PriorChangeId is null
                    ? new LivePartWritePlan(liveScope, new string('c', 64), disk, currentMetres, _fakeLiveDirty, LoadedParent: loadedParent)
                    : new LivePartWritePlan(liveScope, new string('c', 64), disk, currentMetres, _fakeLiveDirty,
                        _fakeLiveDirty && loadedParent is null ? live : disk, live, _fakeLiveDirty ? 0.020 : 0.022,
                        RestoreDirty: !_fakeLiveDirty, LoadedParent: loadedParent);
                return Value(run, new { summary = "Observed an eligible live part.", livePartPlan = livePlan.ToJson() });
            case LivePartWriteRequest.Tool when _livePartEdit:
                var liveAct = LivePartWriteRequest.Parse(run.Payload);
                _fakeLiveDirty = liveAct.Plan.Scope.PriorChangeId is null
                    ? !liveAct.Plan.Scope.Edit.SaveToCurrentPath : liveAct.Plan.RestoreDirty;
                return FakeWriteAct(run, liveAct.ChangeId, liveAct.OwnerSessionId, liveAct.Nonce, liveAct.PlanHash,
                    liveAct.Plan.Scope.Instance, "", null, cancel, liveTarget: liveAct.Plan.Scope.Edit.Target,
                    loadedParent: liveAct.Plan.LoadedParent);
            case CreatedPartWriteScope.Tool when _createdPartWrite || _createdDocumentTypesWrite:
                var createdScope = CreatedPartWriteScope.Parse(run.Payload);
                var createdPlan = createdScope.PriorLease is not null
                    ? new CreatedPartWritePlan(createdScope, Guid.NewGuid(), "Part-renamed", createdScope.Kind is null, new string('c', 64), 57)
                    : new CreatedPartWritePlan(createdScope, Guid.NewGuid(), "Part-renamed", false,
                        TemplateFile: createdScope.PriorChangeId is null ? @"C:\Templates\Part.prtdot" : null,
                        TemplateState: createdScope.PriorChangeId is null ? new WriteFileState(new(1, 2, 4), 115, new string('A', 64)) : null);
                return Value(run, new { summary = "Observed an eligible untitled part.", createdPartPlan = createdPlan.ToJson() });
            case CreatedPartWriteRequest.Tool when _createdPartWrite || _createdDocumentTypesWrite:
                var createdAct = CreatedPartWriteRequest.Parse(run.Payload);
                return FakeWriteAct(run, createdAct.ChangeId, createdAct.OwnerSessionId, createdAct.Nonce, createdAct.PlanHash,
                    createdAct.Plan.Scope.Instance, "", null, cancel, createdPart: createdAct);
            case FirstSaveWriteScope.Tool when _firstSaveWrite:
                var firstScope = FirstSaveWriteScope.Parse(run.Payload);
                var firstPlan = new FirstSaveWritePlan(firstScope, Guid.NewGuid(),
                    firstScope.Direction == FirstSaveDirection.Save ? firstScope.Edit.Title : "Part-renamed", 48, true,
                    new string('A', 64), new(1, 2, 0), firstScope.Direction == FirstSaveDirection.RestoreUntitled
                        ? new WriteFileState(new(1, 2, 5), 178, new string('C', 64)) : null);
                return Value(run, new { summary = "Observed exact first-save scope.", firstSavePlan = firstPlan.ToJson() });
            case FirstSaveWriteRequest.Tool when _firstSaveWrite:
                var firstAct = FirstSaveWriteRequest.Parse(run.Payload);
                return FakeWriteAct(run, firstAct.ChangeId, firstAct.OwnerSessionId, firstAct.Nonce, firstAct.PlanHash,
                    firstAct.Plan.Scope.Instance, "", null, cancel, firstSave: firstAct);
            case StudyCapturePreflightRequest.Tool when _captureMode is not null:
                var captureScope = StudyCapturePreflightRequest.Parse(run.Payload);
                if (_captureMode == "ineligible")
                    return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.PreflightFailed,
                        "Capture requires an eligible live assembly with exactly two independently resolved native parts."), JobTiming.Zero);
                var captureHash = new string('A', 64);
                var capturePlan = new StudyCaptureInspection(captureScope.Instance, captureScope.RunFolder, new(1, 2, 3),
                    [
                        new(captureScope.Source, new(new(1, 2, 4), 10, captureHash), false, 1, captureHash),
                        new(@"C:\Work\child.sldprt", new(new(1, 2, 5), 10, captureHash), true, 2, captureHash),
                        new(@"C:\Work\sibling.sldprt", new(new(1, 2, 6), 10, captureHash), false, 3, captureHash),
                    ], captureHash);
                return Value(run, new { eligible = true,
                    plan = capturePlan.ToPayload(), planSha256 = capturePlan.ComputeHash() });
            case StudyCaptureActRequest.Tool when _captureMode is not null:
                var captureAct = StudyCaptureActRequest.Parse(run.Payload);
                var captureBoundary = new WriteBoundaryIdentity(run.JobId, captureAct.ChangeId, captureAct.OwnerSessionId,
                    captureAct.Plan.Instance, Guid.ParseExact(captureAct.Nonce, "N"), captureAct.PlanHash);
                var captureTransition = new WriteBoundaryRequest(captureBoundary, _workerGeneration!, Guid.NewGuid(),
                    WriteBoundaryStage.Backup, WriteBoundaryStage.Acting, _boundaryDeadlineMs);
                if (!SendBoundary(captureTransition, cancel).Committed)
                    return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.PreflightFailed, "Capture act boundary refused."), JobTiming.Zero);
                if (!SendBoundary(captureTransition with { Nonce = Guid.NewGuid(), Expected = WriteBoundaryStage.Acting,
                    Next = WriteBoundaryStage.Verifying }, cancel).Committed)
                    return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.VerifyFailed, "Capture verification boundary refused."), JobTiming.Zero);
                return _captureMode is "ok" or "malformed-identity" or "malformed-leaves" ? WithWorkerLog(FakeCaptureReceipt(run, captureAct)) :
                    ResultMessage.Failure(run.JobId, new JobError(ErrorCode.SwLost, "Lost the capture result."), JobTiming.Zero);
            case StudyCaptureRecoveryRequest.Tool when _captureMode is not null:
                var captureRecovery = StudyCaptureRecoveryRequest.Parse(run.Payload);
                if (_captureMode == "verify-loss")
                {
                    Send(new PhaseMessage(run.JobId, JobPhase.Verifying));
                    Environment.Exit(3);
                }
                if (_captureMode == "held-modal" && Interlocked.Increment(ref _captureRecoveryAttempts) == 1)
                {
                    Sleep(1200, cancel);
                    return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.SwModalDialog, "Verifier held by a modal."), JobTiming.Zero);
                }
                return _captureMode is "published" or "recovery-only" or "held-modal" ? FakeCaptureReceipt(run, captureRecovery.Approval) :
                    Value(run, new { status = "partial" });
            case StudyVariantRequest.Tool when _studyVariantMode is not null:
                var variant = StudyVariantRequest.Parse(run.Payload);
                if (_studyVariantMode == "preflight-failed")
                    return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.PreflightFailed, "The worker rejected the native profile."), JobTiming.Zero);
                if (_studyVariantMode == "hold" || (_studyVariantMode == "ok-and-hold" && variant.Input.PartLeaf == "captured-second.sldprt"))
                    Sleep(60_000, cancel);
                return WithWorkerLog(FakeVariantReceipt(run, variant));
            case StudyVariantRecoveryRequest.Tool when _studyVariantMode is not null:
                return FakeVariantReceipt(run, StudyVariantRecoveryRequest.Parse(run.Payload).Approval);
            case UnrestrictedSnippetRequest.Tool when _unrestrictedMode is not null:
            {
                var unrestricted = UnrestrictedSnippetRequest.Parse(run.Payload);
                if (_unrestrictedMode == "refuse-floor")
                    return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.PreflightFailed,
                        @"'C:\SwAgentData\fixture.SLDPRT' is inside SW-Agent's private data.") { RuleId = SafetyRules.FloorPrivateDataRoot }, JobTiming.Zero);
                // A drawing has no active configuration: "drawing-*" opens one as a bystander, the target or the active document.
                if (_unrestrictedMode.StartsWith("drawing-", StringComparison.Ordinal))
                {
                    var drawing = new AgentDocumentState("document:" + new string('d', 32), @"C:\Work\drawing.SLDDRW", "drawing - Sheet1",
                        null, false, 1, 3, true);
                    var isTarget = _unrestrictedMode == "drawing-target";
                    return Value(run, new { unrestrictedPlan = new UnrestrictedSnippetPlan(unrestricted, _revision,
                        isTarget ? [drawing] : [], isTarget ? [] : unrestricted.Targets, [drawing]).ToJson() });
                }
                return Value(run, new { unrestrictedPlan = new UnrestrictedSnippetPlan(unrestricted, _revision, [], unrestricted.Targets, []).ToJson() });
            }
            case UnrestrictedSnippetActRequest.Tool when _unrestrictedMode is not null:
                return FakeUnrestrictedAct(run, UnrestrictedSnippetActRequest.Parse(run.Payload), cancel);
            case AgentWriteRequest.Tool when _agentWriteMode is not null:
                var agent = AgentWriteRequest.Parse(run.Payload);
                // "refuse:<rule>" refuses every agent preflight with that classified rule (SPEC/11 §2.2); "refuse-once:<rule>"
                // refuses only the first, as when the user removes the refusing condition before the agent retries (issue #43).
                if (FakeRuleRefusal(run) is { } ruleRefusal)
                    return ruleRefusal;
                if (_agentWriteMode == "owned-budget" && AgentFirstSaveSetScope.IsRequested(agent.Effect, agent.Params))
                    return FakeBudgetSavePreflight(run, agent, cancel);
                if (agent.ExpectedState is { } token && token != FakeStateToken)
                    return FakeStaleState(run, agent);
                if (agent.ActiveConfiguration is { } expected && expected != "Default")
                    return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.PreflightFailed,
                        "The declared configuration is not currently active."), JobTiming.Zero);
                if (_agentWriteMode == "live-save-blocked")
                    return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.PreflightFailed,
                        "live-native-save: Activate the saved standalone part."), JobTiming.Zero);
                if (_agentWriteMode == "missing-baseline" || agent.RecoveryPolicy == "verified-only" &&
                    !_agentWriteMode.StartsWith("closed-", StringComparison.Ordinal))
                    return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.PreflightFailed,
                        _agentWriteMode == "missing-baseline" ? "live-edit: Required live baseline is unavailable." :
                            "live-edit: Verified automatic reversal is unavailable.")
                    {
                        RuleId = _agentWriteMode == "missing-baseline" ? null : SafetyRules.ContractVerifiedOnly,
                    }, JobTiming.Zero);
                // A worker that cut its own preflight result (as ResultShaper does to a long list) sends only part of the plan.
                if (_agentWriteMode == "cut-preflight")
                    return ResultMessage.Success(run.JobId, JsonSerializer.SerializeToElement(new { summary = "Inspected the scope." }),
                        new JobTiming(0, 5, 1, 6), @"C:\SwAgentData\results\preflight.json") with { OriginalResultCharacters = 48_000 };
                // As AgentWritePreflight: a new document is the isolated part creation route, inspected from the default template.
                if (agent.NewDocument == "part")
                    return Value(run, new
                    {
                        agentWritePlan = new AgentWritePlan(_agentWriteMode == "lost-batch-intent" ? agent with { Batch = null } : agent,
                            AgentWritePlan.CreatePart, _revision, RequiresApproval: false,
                            "retain-artifacts", Source: null, Destination: null, Document: null,
                            new JsonObject { ["template"] = @"C:\ProgramData\SOLIDWORKS\templates\Part.prtdot" }).ToJson(),
                    });
                var isAssembly = _agentWriteMode is "live-assembly-features" or "assembly-loaded-part" or "assembly-copy-failed" ||
                    _agentWriteMode.StartsWith("assembly-restamped", StringComparison.Ordinal);
                var documentRef = agent.ExpectedState is null ? "document:" + Guid.NewGuid().ToString("N") : FakeObservedDocumentRef;
                var agentDocument = JsonSerializer.SerializeToNode(new AgentDocumentState(documentRef,
                    "", "Fixture", "Default", !_agentWriteMode.StartsWith("assembly-restamped-flag", StringComparison.Ordinal) ||
                        _agentWriteMode == "assembly-restamped-flagoff", 4, isAssembly ? 2 : 1, true), JsonSerializerOptions.Web)!.AsObject();
                var agentPlan = new AgentWritePlan(agent, isAssembly ? AgentWritePlan.LiveAssemblyEdit : AgentWritePlan.LiveEdit, _revision,
                    RequiresApproval: _agentWriteMode is "scope-drift" or "config-drift" or "observed-drift",
                    isAssembly ? "manual-assembly-copy" : "manual-checked-copy",
                    Source: null, Destination: null, agentDocument,
                    new JsonObject { ["discardUnsaved"] = _agentWriteMode is "scope-drift" or "config-drift" });
                if (agent.ExpectedState is not null)
                    agentPlan.Evidence["observation"] = FakeObservation(FakeStateToken);
                var priorHash = new string('c', 64);
                // SPEC/11 §6.5: a live edit of a saved part whose checkpoint precondition was waived keeps only its disk backup.
                if (_agentWriteMode is "disk-backup-edit" or "disk-backup-edit-checkpoint" or "disk-backup-edit-open" or "weaker-without-waiver")
                {
                    var editedPath = agent.Targets.Single();
                    agentDocument["path"] = editedPath;
                    SafetyWaiver[]? backupWaivers = _agentWriteMode == "weaker-without-waiver" || agent.Waivable is null ? null :
                        [new(SafetyRules.BackupCheckpointPreconditions, [editedPath], "The native checkpoint requires a visible part with one configuration.")];
                    agentPlan = agentPlan with
                    {
                        Source = editedPath,
                        Evidence = new JsonObject { ["disk"] = JsonSerializer.SerializeToNode(new WriteFileState(new(1, 2, 3), 4, FakeDiskSha256), JsonSerializerOptions.Web) },
                        Waivers = backupWaivers,
                        RecoveryLevel = RecoveryLevels.DiskBackup,
                        RecoveryGuarantee = RecoveryLevels.DiskBackup,
                    };
                }
                // SPEC/11 §6.4 with the S6 finding 2: a part a visible assembly loads, which a hidden part (an inserted part) is derived
                // from. Guarded refuses it as the worker does; Ask and Auto plan both as referencing documents. "-unlisted" receipts
                // leave the derived part out of referencingRebuilt, which the bridge must not accept.
                if (_agentWriteMode is "loaded-part-dependents" or "loaded-part-dependents-unlisted" or "loaded-part-dependents-extra" or
                    "loaded-part-dependents-only" or "loaded-part-dependents-only-dirtied")
                {
                    if (!_agentWriteMode.StartsWith("loaded-part-dependents-only", StringComparison.Ordinal) && !SafetyWaivers.Allows(agent.Waivable, SafetyRules.ProofLiveTargetReferenced))
                        return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.PreflightFailed,
                            "live-part: The part must be independently owned. Observed loaded by an open document. Open documents that depend on it: " +
                            FakeDerived + ".") { RuleId = SafetyRules.ProofLiveTargetReferenced }, JobTiming.Zero);
                    // "-only": a visible part with only a derived part open, no referencing assembly. Guarded leaves the derived part
                    // as it is and reports it as stale; Ask and Auto rebuild it under the waiver (SPEC/11 §6.4 item 7).
                    var only = _agentWriteMode.StartsWith("loaded-part-dependents-only", StringComparison.Ordinal);
                    var leave = only && !SafetyWaivers.Allows(agent.Waivable, SafetyRules.ProofLiveTargetReferenced);
                    agentPlan.Evidence["loadedPart"] = new JsonObject
                    {
                        ["parents"] = only ? new JsonArray() : new JsonArray(JsonSerializer.SerializeToNode(new AgentDocumentState(
                            "document:" + Guid.NewGuid().ToString("N"), FakeHolder, "holder.SLDASM", "Default", false, 7, 2, true), JsonSerializerOptions.Web)),
                        ["dependents"] = new JsonArray(JsonSerializer.SerializeToNode(new AgentDocumentState("document:" + Guid.NewGuid().ToString("N"),
                            FakeDerived, "derived.SLDPRT", "Default", false, 5, 1, only), JsonSerializerOptions.Web)),
                        ["rebuildOrder"] = leave ? null : only ? new JsonArray(FakeDerived) : new JsonArray(FakeDerived, FakeHolder),
                    };
                    if (leave)
                        agentPlan.Evidence["loadedPart"]!["leaveDependents"] = true;
                    else
                        agentPlan = agentPlan with
                        {
                            Waivers = [new(SafetyRules.ProofLiveTargetReferenced, only ? ["Fixture", FakeDerived] : ["Fixture", FakeHolder, FakeDerived],
                                "'Fixture' is referenced by holder.SLDASM, and derived.SLDPRT that depends on it.")],
                        };
                }
                // SPEC/11 §6.5: a live edit of a dirty part whose checkpoint precondition was waived keeps an unverified copy.
                if (_agentWriteMode is "unverified-copy-edit" or "unverified-copy-no-record" && agent.Waivable is not null)
                    agentPlan = agentPlan with
                    {
                        Waivers = [new(SafetyRules.BackupCheckpointPreconditions, ["Fixture"], "The native checkpoint requires a visible part with one configuration.")],
                        RecoveryLevel = RecoveryLevels.UnverifiedCopy,
                        RecoveryGuarantee = RecoveryLevels.UnverifiedCopy,
                    };
                // A first save whose splines the checkpoint reader cannot verify starts from an unverified copy, with reduced verification.
                if (_agentWriteMode == "first-save-reduced" && agent.Waivable is not null)
                    agentPlan = agentPlan with
                    {
                        Route = AgentWritePlan.FirstSave, RequiresApproval = true,
                        Destination = Path.Combine(agent.OutputFolder!, agent.Params["fileName"]!.GetValue<string>()),
                        Evidence = new JsonObject { ["outputTree"] = new JsonArray() },
                        Waivers = [new(SafetyRules.BackupCheckpointUnverifiableGeometry, ["Fixture"], "The definition of an equation-driven spline is incomplete.")],
                        RecoveryLevel = RecoveryLevels.UnverifiedCopy,
                        RecoveryGuarantee = RecoveryLevels.UnverifiedCopy,
                        VerificationLevel = RecoveryLevels.VerificationReduced,
                        SkippedComparisons = ["featureSketchAndBodyEvidenceMatched", "copySketchContent", "savedSketchContent"],
                    };
                if (_agentWriteMode is "live-save" or "live-save-wrong")
                {
                    var liveSavePath = agent.Targets.Single();
                    agentDocument["path"] = liveSavePath;
                    var agentDisk = new WriteFileState(new(1, 2, 3), 10, priorHash);
                    agentPlan = agentPlan with
                    {
                        Route = AgentWritePlan.LiveSave, RequiresApproval = true,
                        Source = liveSavePath, Destination = liveSavePath,
                        Evidence = new JsonObject { ["disk"] = JsonSerializer.SerializeToNode(agentDisk, JsonSerializerOptions.Web) },
                    };
                }
                if (_agentWriteMode is "first-save-overwrite" or "first-save-wrong")
                {
                    var leafName = agent.Params["fileName"]!.GetValue<string>();
                    var agentFile = new WriteOutputEntry(leafName, new(1, 2, 3), false, 10, DateTime.UnixEpoch, priorHash);
                    agentPlan = agentPlan with
                    {
                        Route = AgentWritePlan.FirstSave, RequiresApproval = true,
                        Destination = Path.Combine(agent.OutputFolder!, leafName),
                        Evidence = new JsonObject
                        {
                            ["outputTree"] = JsonSerializer.SerializeToNode(new[] { agentFile }, JsonSerializerOptions.Web),
                        },
                    };
                }
                // As AgentWritePreflight.RequireRevision: the worker refuses a closed edit its revision policy excludes before
                // it inspects any file.
                if (_agentWriteMode.StartsWith("closed-", StringComparison.Ordinal) &&
                    StepRevisionQualification.Refusal(_revision, AgentWritePlan.ClosedEdit) is { } closedRefusal)
                    return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.PreflightFailed,
                        $"{AgentWritePlan.ClosedEdit}: {closedRefusal}")
                    {
                        RuleId = StepRevisionQualification.RefusalRule(_revision, AgentWritePlan.ClosedEdit),
                    }, JobTiming.Zero);
                if (_agentWriteMode.StartsWith("closed-", StringComparison.Ordinal))
                {
                    var nativePath = agent.Targets.Single();
                    var nativeLeaf = Path.GetFileName(nativePath);
                    var nativeInputs = FakeInputs(new WritePreflightRequest(agent.Instance, agent.Targets,
                        Path.GetDirectoryName(nativePath)!, NativeEdit: new ClosedPartEdit()), nativeLeaf);
                    agentPlan = new(agent, AgentWritePlan.ClosedEdit, _revision, true, "backup-restore",
                        nativePath, nativePath, null, new JsonObject { ["files"] = nativeInputs.ToJson() });
                }
                var (waivedPlan, waiverRefusal) = FakeWaivers(run, agent, agentPlan);
                if (waiverRefusal is not null)
                    return waiverRefusal;
                return Value(run, new { agentWritePlan = waivedPlan!.ToJson() });
            case AgentWriteActRequest.Tool when _agentWriteMode is not null:
                var agentAct = AgentWriteActRequest.Parse(run.Payload);
                var (actWaivers, actStop) = FakeActRule(run, agentAct);
                if (actStop is not null)
                    return actStop;
                if (_agentWriteMode == "observed-drift" && agentAct.Plan.Request.ExpectedState is not null)
                    return FakeStaleState(run, agentAct.Plan.Request);
                if (_agentWriteMode == "config-drift" && agentAct.Plan.Request.ActiveConfiguration == "Default")
                    return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.PreflightFailed,
                        "The active configuration changed after approval."), JobTiming.Zero);
                if (_agentWriteMode == "scope-drift")
                    return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.PreflightFailed,
                        "live-edit: The live scope changed after approval.") { RuleId = SafetyRules.PlumbingScopeDrift }, JobTiming.Zero);
                // SPEC/11 §6.4 item 6, as AgentWriteAct.EditAssembly: the live copy of a reachable loaded part with unsaved changes
                // failed before the snippet ran; the backup rule has no relaxed path in any mode.
                if (_agentWriteMode == "assembly-copy-failed")
                    return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.PreflightFailed,
                        "The live assembly edit stopped before the snippet ran: the live copy of 'C:\\Work\\pin.SLDPRT', a loaded part with " +
                        "unsaved changes, could not be saved (disk full). Nothing was changed.")
                    {
                        RuleId = SafetyRules.BackupAssemblyComponentCopy,
                    }, JobTiming.Zero);
                if (_agentWriteMode == "owned-budget" && agentAct.Plan.Route == AgentWritePlan.FirstSaveSet &&
                    agentAct.Plan.Request.Params["simulateBackupStop"]?.GetValue<string>() is { } reason)
                {
                    using var receipt = BudgetJournal(run);
                    GuardStage(run, receipt, null, "setup", 1, cancel);
                    GuardStage(run, receipt, null, "workspaceSetup", 2, cancel);
                    return ResultMessage.Failure(run.JobId,
                        new JobError(ErrorCode.UserBusy, "SolidWorks cannot continue the first save."), JobTiming.Zero) with
                    {
                        Findings = reason == "input-released"
                            ? [new JobFinding("ownedInputReleased", "", "The user released SolidWorks input.")]
                            : null,
                    };
                }
                if (_agentWriteMode == "owned-budget" && agentAct.Plan.Route == AgentWritePlan.FirstSaveSet &&
                    agentAct.Plan.Request.Params["simulatePrepassRefusal"]?.GetValue<bool>() == true)
                    return RefuseBudgetSaveSet(run, agentAct, cancel);
                var agentBoundary = new WriteBoundaryIdentity(run.JobId, agentAct.ChangeId, agentAct.OwnerSessionId,
                    agentAct.Plan.Request.Instance, Guid.ParseExact(agentAct.Nonce, "N"), agentAct.PlanHash);
                var agentTransition = new WriteBoundaryRequest(agentBoundary, _workerGeneration!, Guid.NewGuid(),
                    WriteBoundaryStage.Backup, WriteBoundaryStage.Acting, _boundaryDeadlineMs);
                if (_hangWrite == "backup")
                    Thread.Sleep(120_000);
                if (!SendBoundary(agentTransition, cancel).Committed)
                    return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.PreflightFailed, "Act boundary refused."), JobTiming.Zero);
                if (_agentWriteMode == "owned-budget" && agentAct.Plan.Route == AgentWritePlan.FirstSaveSet &&
                    agentAct.Plan.Request.Params["simulateWorkerExit"]?.GetValue<bool>() == true)
                    ExitDuringBudgetSaveSet(run, agentAct, cancel);
                if (_agentWriteMode == "closed-crash")
                    Environment.Exit(3);
                if (_agentWriteMode == "closed-fail")
                    return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.QueryFailed,
                        "The approved file could not be opened exclusively."), JobTiming.Zero);
                if (_agentWriteMode == "partial")
                    return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.QueryFailed, "The live edit stopped after act."), JobTiming.Zero);
                // Issue #64, as AgentWriteAct.EditAssembly: the snippet changed a part the assembly loads; the worker restored it and
                // refuses with the scope rule, marked as having no relaxed path at this site where the mode waives scope rules.
                if (_agentWriteMode == "assembly-loaded-part")
                    return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.VerifyFailed,
                        "The live assembly edit changed 'block.SLDPRT' (dimensions: position 0 value differs by 0.015), which the assembly loads. " +
                        "The live assembly edit never keeps a change to a part the assembly loads: only the part's own live edit may change it " +
                        "(SPEC/11 §6.4). Restored: 'block.SLDPRT', reloaded from the unchanged saved file and verified to match the state before the edit; " +
                        "the assembly was rebuilt once.")
                    {
                        RuleId = SafetyRules.ScopeAssemblyEditLoadedPart,
                        NoRelaxedPath = SafetyWaivers.Allows(agentAct.Plan.Request.Waivable, SafetyRules.ScopeAssemblyEditLoadedPart) ? true : null,
                    }, JobTiming.Zero);
                if (_hangWrite == "exit-on-cancel")
                {
                    cancel.WaitHandle.WaitOne();
                    Environment.Exit(3);
                }
                // Not for the creation a test needs done first.
                if (_hangWrite == "acting" && agentAct.Plan.Route != AgentWritePlan.CreatePart)
                    Thread.Sleep(120_000);
                Sleep(_agentWriteMode == "ack-loss" ? 1600 : 600, cancel);
                if (!SendBoundary(agentTransition with { Nonce = Guid.NewGuid(), Expected = WriteBoundaryStage.Acting,
                    Next = WriteBoundaryStage.Verifying }, cancel).Committed)
                    return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.VerifyFailed, "Verification boundary refused."), JobTiming.Zero);
                if (_hangWrite == "verifying")
                {
                    Send(new PhaseMessage(run.JobId, JobPhase.Verifying)); // as the real worker reports it
                    Thread.Sleep(120_000);
                }
                if (_agentWriteMode is "closed-ok" or "closed-wrong-manifest" || _agentWriteMode.StartsWith("closed-waive:", StringComparison.Ordinal))
                    return FakeAgentFileReceipt(run, agentAct, _agentWriteMode == "closed-wrong-manifest");
                if (agentAct.Plan.Route == AgentWritePlan.CreatePart)
                    return FakeAgentCreatedReceipt(run, agentAct);
                if (_agentWriteMode == "owned-budget" && agentAct.Plan.Route == AgentWritePlan.FirstSaveSet)
                {
                    using var receipt = BudgetJournal(run);
                    GuardStage(run, receipt, null, "setup", 1, cancel);
                    var sequence = 1L;
                    foreach (var target in agentAct.Plan.Request.Targets)
                    {
                        GuardStage(run, receipt, target, "save", ++sequence, cancel);
                        receipt.Record(target + ".saveAs", 1);
                    }
                    if (agentAct.Plan.Request.Params["simulatePrivateContent"]?.GetValue<bool>() == true)
                        return CompleteBudgetSaveSet(run, agentAct);
                    return Value(run, new { stage = "verified", changeId = agentAct.ChangeId, planHash = agentAct.PlanHash,
                        route = agentAct.Plan.Route, recoveryGuarantee = agentAct.Plan.RecoveryGuarantee });
                }
                return WithActWaivers(FakeAgentLiveReceipt(run, agentAct), actWaivers);
            case AgentDiskRestoreRequest.Tool when _agentWriteMode == "disk-backup-edit-open":
                return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.PreflightFailed,
                    "A disk backup is restored only while the part is closed in every SolidWorks session. Observed open and visible. " +
                    "Next step: save or close the part and every assembly that loads it, in every SolidWorks session, then call sw_undo_change again.")
                {
                    RuleId = SafetyRules.ScopeRestoreTargetOpen, NoRelaxedPath = true,
                }, JobTiming.Zero);
            case AgentDiskRestoreRequest.Tool:
            {
                var diskRestore = AgentDiskRestoreRequest.Parse(run.Payload);
                return Value(run, new { diskRestorePlan = new AgentDiskRestorePlan(diskRestore, new WriteFileState(new(1, 2, 3), 7, new string('e', 64)),
                    new WriteFileIdentity(1, 2, 9)).ToJson() });
            }
            case AgentDiskRestoreActRequest.Tool:
            {
                var restoreAct = AgentDiskRestoreActRequest.Parse(run.Payload);
                var restoreBoundary = new WriteBoundaryIdentity(run.JobId, restoreAct.ChangeId, restoreAct.OwnerSessionId,
                    restoreAct.Plan.Request.Instance, Guid.ParseExact(restoreAct.Nonce, "N"), restoreAct.PlanHash);
                var restoreTransition = new WriteBoundaryRequest(restoreBoundary, _workerGeneration!, Guid.NewGuid(),
                    WriteBoundaryStage.Backup, WriteBoundaryStage.Acting, _boundaryDeadlineMs);
                if (!SendBoundary(restoreTransition, cancel).Committed ||
                    !SendBoundary(restoreTransition with { Nonce = Guid.NewGuid(), Expected = WriteBoundaryStage.Acting, Next = WriteBoundaryStage.Verifying },
                        cancel).Committed)
                    return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.PreflightFailed, "Restore boundary refused."), JobTiming.Zero);
                var restoreRoot = Directory.CreateDirectory(Path.Combine(_agentBackups!, restoreAct.ChangeId)).FullName;
                var replaced = Path.Combine(restoreRoot, "replaced-" + Path.GetFileName(restoreAct.Plan.Request.Target));
                File.WriteAllText(replaced, "edited");
                return Value(run, new
                {
                    summary = "Restored the fixture's saved file.", stage = "verified", changeId = restoreAct.ChangeId, planHash = restoreAct.PlanHash,
                    route = AgentDiskRestoreRequest.Route,
                    restored = restoreAct.Plan.Request.Target, sha256 = restoreAct.Plan.Request.BackupSha256, replacedArchive = replaced,
                    backupDir = restoreRoot,
                });
            }
            case AgentDocumentTools.Describe or AgentDocumentTools.Checkpoint when _agentWriteMode == "document-stale":
                return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.PreflightFailed,
                    "The document reference is stale or unavailable on this worker."), JobTiming.Zero);
            case AgentDocumentTools.Checkpoint when _hangWrite == "checkpoint":
                Thread.Sleep(120_000);
                return Value(run, new { });
            case AgentDocumentTools.Checkpoint when _agentWriteMode == "checkpoint-wrong":
                return Value(run, new { documentRef = "document:" + Guid.NewGuid().ToString("N"), checkpointId = "unknown" });
            case AgentDocumentTools.CleanupPreflight when _agentWriteMode == "waived-cleanup-risk":
                return FakeWaivedCleanupPreflight(run);
            case AgentDocumentTools.CleanupPreflight when _agentWriteMode == "owned-budget":
                return FakeBudgetCleanupPreflight(run, cancel);
            case AgentDocumentTools.CleanupPreflight when _agentWriteMode is "cleanup-wrong" or "assembly-cleanup-wrong":
                var cleanupScope = AgentCleanupRequest.Parse(run.Payload);
                var assemblyCleanup = _agentWriteMode == "assembly-cleanup-wrong";
                var cleanupDocument = new AgentDocumentState("document:" + Guid.NewGuid().ToString("N"),
                    "", "Fixture", "Default", true, 1, assemblyCleanup ? 2 : 1, true);
                return Value(run, new { cleanupPlan = JsonSerializer.SerializeToNode(
                    new AgentCleanupPlan(cleanupScope, new(cleanupScope.ArtifactRefs.Single(), cleanupScope.PriorChangeId!, cleanupDocument),
                        AssemblyEditEvidence: assemblyCleanup ? new JsonObject() : null),
                    JsonSerializerOptions.Web) });
            case AgentDocumentTools.CleanupAct when _agentWriteMode is "cleanup-wrong" or "assembly-cleanup-wrong" or "owned-budget":
            {
                using var cleanupBudgetJournal = _agentWriteMode == "owned-budget" ? BudgetJournal(run) : null;
                var cleanupAct = AgentCleanupActRequest.Parse(run.Payload);
                if (cleanupBudgetJournal is not null)
                {
                    GuardStage(run, cleanupBudgetJournal, null, "setup", 1, cancel);
                    GuardStage(run, cleanupBudgetJournal, cleanupAct.Plan.Artifact.ArtifactRef, "backup", 2, cancel);
                    if (cleanupAct.Plan.Artifact.Document.Title == "Cleanup backup budget")
                        return ResultMessage.Failure(run.JobId,
                            new JobError(ErrorCode.VerifyIncomplete, "The cleanup budget stopped before capturing a backup."), JobTiming.Zero) with
                        {
                            Findings = [new JobFinding("cleanupBudgetStop", cleanupAct.Plan.Artifact.ArtifactRef,
                                JsonSerializer.Serialize(new { stage = "readReopenedContent",
                                    documentRef = cleanupAct.Plan.Artifact.Document.DocumentRef }))],
                        };
                }
                var cleanupBoundary = new WriteBoundaryIdentity(run.JobId, cleanupAct.ChangeId, cleanupAct.OwnerSessionId,
                    cleanupAct.Plan.Instance, Guid.ParseExact(cleanupAct.Nonce, "N"), cleanupAct.PlanHash);
                var cleanupTransition = new WriteBoundaryRequest(cleanupBoundary, _workerGeneration!, Guid.NewGuid(),
                    WriteBoundaryStage.Backup, WriteBoundaryStage.Acting, _boundaryDeadlineMs);
                if (!SendBoundary(cleanupTransition, cancel).Committed)
                    return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.VerifyFailed, "Cleanup boundary refused."), JobTiming.Zero);
                if (_hangWrite == "acting")
                    Thread.Sleep(120_000);
                if (!SendBoundary(cleanupTransition with { Nonce = Guid.NewGuid(), Expected = WriteBoundaryStage.Acting,
                        Next = WriteBoundaryStage.Verifying }, cancel).Committed)
                    return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.VerifyFailed, "Cleanup boundary refused."), JobTiming.Zero);
                return Value(run, new { stage = "verified", changeId = cleanupAct.ChangeId, planHash = cleanupAct.PlanHash,
                    route = cleanupAct.Plan.Route, recoveryGuarantee = cleanupAct.Plan.RecoveryGuarantee,
                    computeMs = run.OwnedStagePlan?.InitialAllowanceMs ?? run.Deadlines.ComputeMs, artifacts = Array.Empty<object>() });
            }
            case WritePreflightRequest.Tool:
                var scope = WritePreflightRequest.Parse(run.Payload);
                if (scope.OutputFolder.EndsWith("output-slow", StringComparison.Ordinal))
                    Sleep(5000, cancel);
                if (_openStepSource is { } mode && !scope.AllowLiveSource && mode != "unexpected-token")
                    return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.PreflightFailed,
                        "The source is already open in SolidWorks."), JobTiming.Zero);
                var inputs = _closedStep && scope.StepFileName is { } leaf ? FakeInputs(scope, leaf) : null;
                if (_openStepSource is null or "missing-mode-and-token")
                    return Value(run, new { summary = "Inspected the closed export scope.", scope.OutputFolder, scope.Instance,
                        closedStepInputs = inputs?.ToJson() });
                var sourceOpen = _openStepSource is not ("closed" or "token-on-closed");
                if (_openStepSource is not ("closed" or "missing-token") && inputs is not null)
                    inputs = inputs with
                    {
                        LiveSourceToken = _openStepSource == "invalid-token" ? new string('C', 64) : new string('c', 64),
                        ServiceOpenStep = scope.ServiceOpenStep,
                    };
                return Value(run, new { summary = "Inspected the export scope.", scope.OutputFolder, scope.Instance,
                    sourceOpen, closedStepInputs = inputs?.ToJson() });
            case WriteActRequest.Tool:
                var act = WriteActRequest.Parse(run.Payload);
                if (_openStepSource == "valid" && act.Plan.LiveSourceToken != new string('c', 64))
                    return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.PreflightFailed,
                        "The approved open source token is missing or differs from preflight."), JobTiming.Zero);
                return WithWorkerLog(FakeWriteAct(run, act.ChangeId, act.OwnerSessionId, act.Nonce, act.PlanHash, act.Plan.Instance,
                    act.Plan.FileName, act.Plan.Package, cancel));
            case PackageDryRunPreflightRequest.Tool:
                var packageCheck = PackageDryRunPreflightRequest.Parse(run.Payload);
                return Value(run, new { summary = "Inspected the source and output folders.", packageDryRunScope = packageCheck.Package.Parameters });
            case PackageDryRunActRequest.Tool:
                var packageAct = PackageDryRunActRequest.Parse(run.Payload);
                var boundary = new WriteBoundaryIdentity(run.JobId, packageAct.ChangeId, packageAct.OwnerSessionId,
                    packageAct.Plan.Instance, Guid.ParseExact(packageAct.Nonce, "N"), packageAct.PlanHash);
                var next = new WriteBoundaryRequest(boundary, _workerGeneration!, Guid.NewGuid(),
                    WriteBoundaryStage.Backup, WriteBoundaryStage.Acting, _boundaryDeadlineMs);
                if (!SendBoundary(next, cancel).Committed)
                    return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.PreflightFailed, "Dry-run boundary refused."), JobTiming.Zero);
                if (_stopAfterActing)
                    return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.QueryFailed, "The dry run stopped."), JobTiming.Zero);
                Sleep(1500, cancel);
                if (!SendBoundary(next with { Nonce = Guid.NewGuid(), Expected = WriteBoundaryStage.Acting,
                    Next = WriteBoundaryStage.Verifying }, cancel).Committed)
                    return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.VerifyFailed, "Dry-run verification refused."), JobTiming.Zero);
                if (_packageDryRunWrites)
                    return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.VerifyFailed, @"Unexpected write at C:\Work\converted\sample.txt."), JobTiming.Zero);
                if (_packageDryRunVerifiedCancelled)
                    return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.Cancelled, "The dry run was cancelled."), JobTiming.Zero)
                        with { Findings = [new("dryRunVerified", @"C:\Work\converted", "Verified empty diff after cancellation.")] };
                return Value(run, new { summary = "Ran the script.", dryRun = true,
                    stage = _packageDryRunUnsealed ? null : "verified", verification = new { expectedDiff = "empty" },
                    scriptId = PackageWriteBinding.SupportedId, packageVersion = packageAct.Plan.Package.PackageVersion,
                    manifestSha256 = packageAct.Plan.Package.ManifestSha256, scriptSha256 = packageAct.Plan.Package.ScriptSha256,
                    parameters = packageAct.Plan.Package.Parameters, planHash = packageAct.PlanHash });
            case WriteRecoveryRequest.RestorePreviewTool when _loadedRestore:
                return FakeLoadedRestorePreview(run, WriteRecoveryRequest.Parse(run.Payload));
            case WriteRestoreRequest.Tool when _loadedRestore:
                return FakeLoadedRestoreAct(run, WriteRestoreRequest.Parse(run.Payload), cancel);
            case WriteRecoveryRequest.RestorePreviewTool:
                var previous = WriteRecoveryRequest.Parse(run.Payload);
                var review = FakeRestoreInputs(previous).ToJson();
                return Value(run, new { summary = "Inspected the STEP and its previous backup.", stepRestoreInputs = review });
            case WriteRestoreRequest.Tool:
                var restore = WriteRestoreRequest.Parse(run.Payload);
                return FakeWriteAct(run, restore.ChangeId, restore.OwnerSessionId, restore.Nonce, restore.PlanHash,
                    restore.Plan.Instance, restore.Plan.FileName, restore.Plan.Package, cancel);
            case WriteRecoveryRequest.Tool:
                var interrupted = WriteRecoveryRequest.Parse(run.Payload);
                if (_hangWrite == "recovery")
                    Sleep(120_000, cancel);
                var stage = _stepRecovery == "retryable-then-restored"
                    ? Interlocked.Increment(ref _stepRecoveryAttempts) == 1 ? "retryable" : "restored"
                    : _stepRecovery ?? "restored";
                // "restored-unpublished": the recovery found the destination untouched.
                var untouched = stage == "restored-unpublished";
                if (untouched)
                    stage = "restored";
                return WithWorkerLog(Value(run, new { stage, changeId = interrupted.ChangeId, nothingPublished = untouched,
                    destination = Path.Combine(interrupted.OutputFolder, interrupted.FileName),
                    detail = stage == "conflict" ? "The destination is open in SolidWorks." : null }));
            case "test_owned_stop_hold":
                return HoldOff(run, cancel);
            case "test_sleep":
                var seconds = run.Payload.TryGetProperty("seconds", out var s) ? s.GetInt32() : 180;
                Sleep(seconds * 1000, cancel);
                return Value(run, new { summary = $"slept {seconds} s" });
            case "sw_references":
                var file = run.Payload.GetProperty("file").GetString()!;
                var ms = int.Parse(file[(file.IndexOf("open-", StringComparison.Ordinal) + 5)..].Split('.')[0], CultureInfo.InvariantCulture);
                Send(new PhaseMessage(run.JobId, JobPhase.OpeningDocument));
                Sleep(ms, cancel);
                Send(new PhaseMessage(run.JobId, JobPhase.Running));
                return Value(run, new { summary = "1 reference", columns = ReferenceColumns, rows = new[] { new object[] { @"C:\Work\a.SLDPRT", "part", true } }, total = 1 });
            default:
                var path = run.Payload.TryGetProperty("file", out var f) ? f.GetString()! : "";
                if (path.Contains("finding-", StringComparison.Ordinal))
                {
                    if (path.Contains("finding-read-only", StringComparison.Ordinal))
                    {
                        var finding = new JobFinding("leftReadOnly", @"C:\Fixture\Handoff.sldprt", "SolidWorks still reports the document as read-only.");
                        return Value(run, new { summary = "Read complete" }) with
                        {
                            Findings = [finding, finding with { Path = finding.Path.ToUpperInvariant() },
                                new("shownForUser", @"C:\Fixture\OtherFinding.sldprt", "Shown in SolidWorks.")],
                        };
                    }
                    if (path.Contains("poll", StringComparison.Ordinal))
                        Sleep(1200, cancel);
                    var result = path.Contains("error", StringComparison.Ordinal)
                        ? ResultMessage.Failure(run.JobId, new JobError(ErrorCode.QueryFailed, "Read failed."), JobTiming.Zero)
                        : Value(run, new { summary = "read complete" });
                    return result with { Findings = [new("shownForUser", @"C:\Work\outside.SLDPRT", "Shown in SolidWorks.")] };
                }
                var big = path.Contains("big", StringComparison.Ordinal);
                var count = big ? 2000 : 3;
                var rows = Enumerable.Range(0, count).Select(i => new object[] { $"Feature{i}" + (big ? new string('x', 40) : ""), "Extrusion", false, 0 }).ToArray();
                return Value(run, new { summary = $"{count} features", columns = FeatureColumns, rows, total = count });
        }
    }

    // As AgentWriteAct's Create: the verified receipt names the retained untitled part, and "result" is what the snippet returned
    // ("large-result" returns a value far over the 20,000-character result cap; "large-result-wrong" also names another plan).
    private static ResultMessage FakeAgentCreatedReceipt(RunMessage run, AgentWriteActRequest act)
    {
        var title = act.Plan.Request.Params["fixtureTitle"]?.GetValue<string>() ?? "Part1";
        var document = new AgentDocumentState("document:" + Guid.NewGuid().ToString("N"), "", title, "Default", true, 1, 1, true);
        var artifact = new AgentDocumentArtifact("artifact:" + Guid.NewGuid().ToString("N"), act.ChangeId, document);
        if (_agentWriteMode == "owned-budget")
        {
            var refresh = act.Plan.Request.Params["simulateCaptureRefresh"]?.GetValue<string>();
            double? milliseconds = refresh switch
            {
                "unmeasured" or "truncated" => null,
                "zero" => 0,
                _ => 4_000d + 1_000 * BudgetArtifacts.Count,
            };
            BudgetArtifacts.Add(document.DocumentRef, (artifact, milliseconds));
            CleanupTimingJournal.RecordGenerationOwnershipInventory(
                new DataRoot(Path.GetDirectoryName(_agentBackups!)!).ResultsDir,
                new(_workerGeneration!, [.. BudgetArtifacts.Values.Select(value => value.Artifact)], act.Plan.Request.Instance));
            using var capture = BudgetJournal(run);
            capture.RecordOwnedCapture(artifact, 125);
            capture.Record("track", 12);
            if (refresh == "truncated")
                capture.Record(new string('x', 8 * 1024 * 1024), 1);
            capture.RecordOwnedCapture(artifact, milliseconds);
        }
        return Value(run, new JsonObject
        {
            ["summary"] = "Created and verified an isolated untitled part.",
            ["result"] = _agentWriteMode is "large-result" or "large-result-wrong"
                ? (JsonNode)string.Concat(Enumerable.Repeat("<\"é\\中>", 6_000))
                : act.Plan.Request.Code.Length,
            ["document"] = JsonSerializer.SerializeToNode(document, JsonSerializerOptions.Web),
            ["artifacts"] = new JsonArray(JsonSerializer.SerializeToNode(
                artifact, JsonSerializerOptions.Web)),
            ["verification"] = new JsonObject { ["bystandersPreserved"] = true, ["noNativeSave"] = true },
            ["changeId"] = act.ChangeId,
            ["planHash"] = _agentWriteMode == "large-result-wrong" ? new string('0', 64) : act.PlanHash,
            ["stage"] = "verified",
            ["route"] = act.Plan.Route,
            ["revision"] = act.Plan.Revision,
            ["recoveryPolicy"] = act.Plan.Request.RecoveryPolicy,
            ["recoveryGuarantee"] = act.Plan.RecoveryGuarantee,
        });
    }

    private static CleanupTimingJournal BudgetJournal(RunMessage run) =>
        new(new DataRoot(Path.GetDirectoryName(_agentBackups!)!).ResultsDir, run.JobId, run.Deadlines.ComputeMs,
            staged: run.OwnedStagePlan is not null, maxGuardStages: run.OwnedStagePlan?.StageStarts);

    private static void GuardStage(RunMessage run, CleanupTimingJournal journal, string? member, string stage, long sequence,
        CancellationToken cancel, bool complete = true)
    {
        var started = Stopwatch.GetTimestamp();
        if (!journal.RecordGuardStageStart(sequence, member, stage))
            throw new IOException("Cannot record the fixture stage.");
        Send(new StageMessage(run.JobId, member, stage, sequence));
        while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(5))
        {
            lock (Gate)
            {
                if (_latestClock is { } accepted && accepted.JobId == run.JobId && accepted.StageSeq == sequence)
                {
                    journal.RecordGuardStageAllowance(sequence, accepted.StageAllowanceMs);
                    if (complete)
                        journal.RecordGuardStageEnd(sequence, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                    return;
                }
            }
            Sleep(5, cancel);
        }
        throw new IOException($"No bridge acknowledgement for fixture stage {stage} #{sequence}.");
    }

    private static void RecordBudgetOwnership(RunMessage run, InstanceRef instance)
    {
        var data = new DataRoot(Path.GetDirectoryName(_agentBackups!)!);
        CleanupTimingJournal.RecordOwnershipInventory(data.ResultsDir, run.JobId,
            new(_workerGeneration!, [.. BudgetArtifacts.Values.Select(value => value.Artifact)], instance));
    }

    private static ResultMessage FakeBudgetCleanupPreflight(RunMessage run, CancellationToken cancel)
    {
        using var receipt = BudgetJournal(run);
        var request = AgentCleanupRequest.Parse(run.Payload);
        var match = BudgetArtifacts.Values.SingleOrDefault(value =>
            value.Artifact.ArtifactRef == request.ArtifactRefs.Single() && value.Artifact.ChangeId == request.PriorChangeId);
        if (match.Artifact?.Document.Title == "Pause setup")
            Sleep(60_000, cancel);
        GuardStage(run, receipt, null, "setup", 1, cancel);
        RecordBudgetOwnership(run, request.Instance);
        GuardStage(run, receipt, request.ArtifactRefs.Single(), "inspectMember", 2, cancel);
        if (match.Artifact?.Document.Title == "Pause inspect")
            Sleep(60_000, cancel);
        if (match.Artifact is null)
            return ResultMessage.Failure(run.JobId,
                new JobError(ErrorCode.PreflightFailed, "The current worker has no matching owned artifact."), JobTiming.Zero);
        var plan = new AgentCleanupPlan(request, match.Artifact, CaptureMilliseconds: match.Milliseconds);
        return Value(run, new { cleanupPlan = JsonSerializer.SerializeToNode(plan, JsonSerializerOptions.Web) });
    }

    private static void ExitDuringBudgetSaveSet(RunMessage run, AgentWriteActRequest act, CancellationToken cancel)
    {
        var scope = AgentFirstSaveSetScope.Read(act.Plan, requirePartEvidence: true);
        var targets = scope.Targets;
        var root = Path.Combine(_agentBackups!, act.ChangeId);
        var data = new DataRoot(Path.GetDirectoryName(_agentBackups!)!);
        using var journal = BudgetJournal(run);
        GuardStage(run, journal, null, "setup", 1, cancel);
        GuardStage(run, journal, targets[0].Document.DocumentRef, "save", 2, cancel);
        GuardStage(run, journal, targets[1].Document.DocumentRef, "save", 3, cancel, complete: false);
        CleanupTimingJournal.RecordOwnershipInventory(data.ResultsDir, run.JobId, new(_workerGeneration!,
            [.. BudgetArtifacts.Values.Select(value => value.Artifact)]));
        var files = targets.Select(target => new JsonObject
        {
            ["destination"] = target.Destination,
            ["previousDocumentRef"] = target.Document.DocumentRef,
            ["status"] = "not-saved",
        }).ToArray();
        var saved = targets[0];
        var hash = new string('b', 64);
        files[0]["status"] = "saved";
        files[0]["verified"] = true;
        files[0]["document"] = JsonSerializer.SerializeToNode(saved.Document with { Path = saved.Destination, Dirty = false }, JsonSerializerOptions.Web);
        files[0]["nativeSha256"] = hash;
        files[0]["nativeFile"] = JsonSerializer.SerializeToNode(new WriteFileState(new(1, 2, 3), 10, hash), JsonSerializerOptions.Web);
        files[0]["checkpointCopy"] = Path.Combine(root, "1", "checkpoint", "copy.sldprt");
        files[0]["savedVerificationCopy"] = Path.Combine(root, "1", "reopened.sldprt");
        files[1]["status"] = "unverified";
        journal.Record(new string('x', 8 * 1024 * 1024), 1);
        journal.RecordOwnershipMutation(saved.Document.DocumentRef);
        journal.RecordOwnedSave(saved.Document.DocumentRef);
        journal.RecordOwnershipMutation(targets[1].Document.DocumentRef);
        if (act.Plan.Request.Params["simulateClosedArtifactRef"]?.GetValue<string>() is { } closedRef)
        {
            var closedArtifact = BudgetArtifacts.Values.Single(value => value.Artifact.ArtifactRef == closedRef).Artifact;
            journal.RecordOwnershipMutation(closedArtifact.Document.DocumentRef);
            journal.RecordVerifiedClose(closedRef);
        }
        journal.RecordCleanupInterruption(new JsonObject
        {
            ["artifactRef"] = targets[1].ArtifactRef,
            ["stage"] = "save",
        });
        var progress = new JsonObject
        {
            ["changeId"] = act.ChangeId,
            ["planHash"] = act.PlanHash,
            ["stoppedAt"] = new JsonObject { ["documentRef"] = targets[1].Document.DocumentRef, ["stage"] = "saveAs" },
            ["files"] = new JsonArray(files),
        };
        AtomicFile.Write(Path.Combine(root, "agent-first-save-set.json"), JsonSerializer.SerializeToUtf8Bytes(progress),
            flushToDisk: true);
        var unexpectedMember = targets[2].Document.DocumentRef;
        if (journal.RecordGuardStageStart(4, unexpectedMember, "unexpected"))
            Send(new StageMessage(run.JobId, unexpectedMember, "unexpected", 4));
        Environment.Exit(9);
    }

    private static ResultMessage RefuseBudgetSaveSet(RunMessage run, AgentWriteActRequest act, CancellationToken cancel)
    {
        var scope = AgentFirstSaveSetScope.Read(act.Plan, requirePartEvidence: true);
        using var journal = BudgetJournal(run);
        GuardStage(run, journal, null, "setup", 1, cancel);
        GuardStage(run, journal, null, "prepass", 2, cancel);
        var member = scope.Targets[1];
        var difference = $"Save-set member {member.Document.DocumentRef} ('{member.Document.Title}'): equation text differs.";
        var root = Directory.CreateDirectory(Path.Combine(_agentBackups!, act.ChangeId)).FullName;
        var files = scope.Targets.Select(target => new
        {
            destination = target.Destination, previousDocumentRef = target.Document.DocumentRef, status = "not-saved",
        });
        AtomicFile.Write(Path.Combine(root, "agent-first-save-set.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            changeId = act.ChangeId, planHash = act.PlanHash, files, difference,
            stoppedAt = new { stage = "prepass", documentRef = member.Document.DocumentRef }, stopReason = "set-refused",
        }));
        return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.SetRefused, difference), JobTiming.Zero);
    }

    private static ResultMessage CompleteBudgetSaveSet(RunMessage run, AgentWriteActRequest act)
    {
        var scope = AgentFirstSaveSetScope.Read(act.Plan, requirePartEvidence: true);
        var root = Directory.CreateDirectory(Path.Combine(_agentBackups!, act.ChangeId)).FullName;
        var hash = new string('b', 64);
        var files = new JsonArray([.. scope.Targets.Select((target, index) =>
        {
            var member = Path.Combine(root, (index + 1).ToString(CultureInfo.InvariantCulture));
            return new JsonObject
            {
                ["destination"] = target.Destination,
                ["previousDocumentRef"] = target.Document.DocumentRef,
                ["status"] = "saved",
                ["verified"] = true,
                ["document"] = JsonSerializer.SerializeToNode(target.Document with
                    { Path = target.Destination, Dirty = false }, JsonSerializerOptions.Web),
                ["nativeSha256"] = hash,
                ["nativeFile"] = JsonSerializer.SerializeToNode(new WriteFileState(new(1, 2, 3), 10, hash), JsonSerializerOptions.Web),
                ["checkpointCopy"] = Path.Combine(member, "checkpoint", "copy.sldprt"),
                ["savedVerificationCopy"] = Path.Combine(member, "reopened.sldprt"),
            };
        })]);
        AtomicFile.Write(Path.Combine(root, "agent-first-save-set.json"), JsonSerializer.SerializeToUtf8Bytes(
            new { changeId = act.ChangeId, planHash = act.PlanHash, files }));
        return Value(run, new
        {
            stage = "verified", changeId = act.ChangeId, planHash = act.PlanHash, route = act.Plan.Route,
            recoveryGuarantee = act.Plan.RecoveryGuarantee, files,
            verification = new { bystandersPreserved = true, savedPathsAndLiveRemapsVerified = true },
        });
    }

    private static ResultMessage FakeBudgetSavePreflight(RunMessage run, AgentWriteRequest request, CancellationToken cancel)
    {
        using var receipt = BudgetJournal(run);
        var pause = request.Params["simulatePreflightPause"]?.GetValue<string>();
        var hasOwnedTarget = request.Targets.Any(BudgetArtifacts.ContainsKey);
        if (pause == "setup" && hasOwnedTarget)
            Sleep(60_000, cancel);
        var leaves = AgentFirstSaveSetScope.FileNames(request);
        var folder = request.OutputFolder!;
        var targets = new List<AgentFirstSaveSetTarget>();
        double? milliseconds = 0d;
        GuardStage(run, receipt, null, "setup", 1, cancel);
        RecordBudgetOwnership(run, request.Instance);
        var index = 0;
        foreach (var (target, leaf) in request.Targets.Zip(leaves))
        {
            GuardStage(run, receipt, OwnedStagePlan.TargetRef(index), "inspectMember", index + 2, cancel);
            if (pause == "inspect" && hasOwnedTarget)
                Sleep(60_000, cancel);
            index++;
            if (!BudgetArtifacts.TryGetValue(target, out var capture))
                return ResultMessage.Failure(run.JobId,
                    new JobError(ErrorCode.PreflightFailed, "The current worker has no matching owned artifact."), JobTiming.Zero);
            targets.Add(new(target, Path.Combine(folder, leaf), capture.Artifact.Document,
                capture.Artifact.ArtifactRef, capture.Artifact.ChangeId, new(new string('a', 64), 1)));
            receipt.Record(target + ".readContent", 1);
            milliseconds += capture.Milliseconds;
        }

        if (request.Params["simulatePrivateContent"]?.GetValue<bool>() == true)
        {
            var changeId = run.Payload.GetProperty(AgentFirstSaveSetScope.PreflightChangeField).GetString()!;
            var directory = Directory.CreateDirectory(AgentFirstSaveSetScope.PreflightDirectory(
                Path.GetDirectoryName(_agentBackups!)!, changeId)).FullName;
            File.WriteAllText(Path.Combine(directory, AgentFirstSaveSetScope.PreflightContentName),
                JsonSerializer.Serialize(targets.ToDictionary(target => target.Document.DocumentRef, _ => "private Exact content",
                    StringComparer.Ordinal)));
        }

        WriteOutputEntry[] output = [];
        if (request.Params["simulatePrepassRefusal"]?.GetValue<bool>() == true)
        {
            output = [.. targets.Where(target => File.Exists(target.Destination)).Select((target, item) =>
                new WriteOutputEntry(Path.GetFileName(target.Destination), new(1, 2, (ulong)item + 10), false,
                    new FileInfo(target.Destination).Length, File.GetLastWriteTimeUtc(target.Destination), new string('a', 64)))];
        }
        var scope = new AgentFirstSaveSetScope(folder, new(1, 2, 3), output, [.. targets], milliseconds);
        var plan = new AgentWritePlan(request, AgentWritePlan.FirstSaveSet, _revision, true,
            "manual-checked-copy", null, null, null, new JsonObject { ["saveSet"] = scope.ToJson() });
        return Value(run, new { agentWritePlan = plan.ToJson() });
    }

    // The saved bytes of the fake disk-backup live edit's part, and their hash (SPEC/11 §6.5).
    private static readonly byte[] FakeDiskBytes = [1, 2, 3, 4];
    private static readonly string FakeDiskSha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(FakeDiskBytes));

    private static ResultMessage FakeAgentLiveReceipt(RunMessage run, AgentWriteActRequest act)
    {
        var fields = new JsonObject
        {
            ["stage"] = "verified", ["changeId"] = act.ChangeId, ["planHash"] = act.PlanHash,
            ["recoveryPolicy"] = act.Plan.Request.RecoveryPolicy, ["recoveryGuarantee"] = act.Plan.RecoveryGuarantee,
            ["route"] = act.Plan.Route,
        };
        if (_agentWriteMode == "live-edit-wrong")
            return Value(run, fields);
        var root = Path.Combine(_agentBackups!, act.ChangeId);
        if (act.Plan.RecoveryLevel == RecoveryLevels.DiskBackup && act.Plan.Route == AgentWritePlan.LiveEdit)
        {
            // SPEC/11 §6.5 disk-backup: no checkpoint; the saved file's backup in the change's folder.
            Directory.CreateDirectory(root);
            var backup = Path.Combine(root, "backup.SLDPRT");
            File.WriteAllBytes(backup, FakeDiskBytes);
            var edited = act.Plan.Document!.Deserialize<AgentDocumentState>(JsonSerializerOptions.Web)! with { Dirty = true };
            fields["document"] = JsonSerializer.SerializeToNode(edited, JsonSerializerOptions.Web);
            fields["diskBackup"] = backup;
            fields["verification"] = new JsonObject { ["bystandersPreserved"] = true, ["savedFilesPreserved"] = true };
            if (_agentWriteMode == "disk-backup-edit-checkpoint")
                fields["checkpointId"] = "checkpoint-" + Guid.NewGuid().ToString("N");
            return Value(run, fields);
        }
        if (act.Plan.RecoveryLevel == RecoveryLevels.UnverifiedCopy)
            return FakeUnverifiedCopyReceipt(run, act, fields, root);
        var prior = act.Plan.Document!.Deserialize<AgentDocumentState>(JsonSerializerOptions.Web)!;
        var firstSave = act.Plan.Route == AgentWritePlan.FirstSave;
        var assembly = act.Plan.Route == AgentWritePlan.LiveAssemblyEdit;
        var liveEdit = assembly || act.Plan.Route == AgentWritePlan.LiveEdit;
        // SPEC/12: "assembly-restamped" reports a repeated capture, whose checkpoint holds the document under the moved update stamp.
        // The suffixes spoil that report one way each.
        var captured = prior;
        if (_agentWriteMode?.StartsWith("assembly-restamped", StringComparison.Ordinal) == true)
        {
            captured = prior with { Stamp = prior.Stamp + 1 };
            if (_agentWriteMode.StartsWith("assembly-restamped-flag", StringComparison.Ordinal))
                captured = captured with { Dirty = _agentWriteMode != "assembly-restamped-flagoff" };
            if (_agentWriteMode == "assembly-restamped-other")
                captured = captured with { Title = "Another" };
            if (_agentWriteMode != "assembly-restamped-unreported")
                fields["checkpointRepeated"] = new JsonObject
                {
                    ["stampBefore"] = prior.Stamp + (_agentWriteMode == "assembly-restamped-wrong-before" ? 1 : 0),
                    ["stampAfter"] = captured.Stamp + (_agentWriteMode == "assembly-restamped-wrong-after" ? 1 : 0),
                };
            // "-flag-silent" holds the flag on without reporting it.
            if (fields["checkpointRepeated"] is JsonObject account && _agentWriteMode != "assembly-restamped-flag-silent")
                (account["saveFlagBefore"], account["saveFlagAfter"]) = (prior.Dirty, captured.Dirty);
        }
        var current = captured with { Path = act.Plan.Destination ?? prior.Path, Dirty = liveEdit };
        var id = "checkpoint-" + Guid.NewGuid().ToString("N");
        var checkpointFolder = Directory.CreateDirectory(Path.Combine(root, id)).FullName;
        var checkpoint = new AgentDocumentCheckpoint(id, captured, assembly ? "manual-assembly-copy" : "manual-recovery-from-checked-copy",
            Path.Combine(checkpointFolder, Path.ChangeExtension(id, assembly ? ".sldasm" : NativeExtension)),
            new string('a', 64), new string('b', 64), null, ["fixture verified"], []);
        File.WriteAllText(Path.Combine(checkpointFolder, "checkpoint.json"), JsonSerializer.Serialize(checkpoint, JsonSerializerOptions.Web));
        fields["checkpoint"] = JsonSerializer.SerializeToNode(checkpoint, JsonSerializerOptions.Web);
        fields["checkpointId"] = id;
        fields["document"] = JsonSerializer.SerializeToNode(current, JsonSerializerOptions.Web);
        fields["verification"] = new JsonObject { ["bystandersPreserved"] = true };
        var verification = fields["verification"]!.AsObject();
        if (assembly)
        {
            fields["created"] = new JsonObject();
            fields["removed"] = new JsonObject();
            fields["changed"] = new JsonObject();
            fields["moved"] = new JsonArray();
            fields["returned"] = new JsonArray();
        }
        if (liveEdit)
        {
            verification["savedFilesPreserved"] = true;
            if (act.Plan.Evidence["loadedPart"] is JsonObject)
            {
                // SPEC/11 §6.4 item 3: the derived part is rebuilt first, then the referencing assembly; both turned dirty.
                verification["healthPreserved"] = true;
                var only = _agentWriteMode?.StartsWith("loaded-part-dependents-only", StringComparison.Ordinal) == true;
                var leave = act.Plan.Evidence["loadedPart"]!["leaveDependents"] is not null;
                fields["referencingRebuilt"] = _agentWriteMode == "loaded-part-dependents-unlisted" ? new JsonArray(FakeHolder)
                    : leave ? new JsonArray() : only ? new JsonArray(FakeDerived) : new JsonArray(FakeDerived, FakeHolder);
                if (leave)
                    fields["staleReferencing"] = new JsonArray(FakeDerived);
                // "-extra" names a document the plan did not list, which the bridge must not accept.
                fields["dirtiedReferencing"] = _agentWriteMode == "loaded-part-dependents-extra"
                    ? new JsonArray(FakeDerived, FakeHolder, @"C:\Work\unlisted.SLDPRT")
                    // "-only-dirtied" reports a derived part Guarded left as it was as dirtied, which the bridge must not accept.
                    : leave ? (_agentWriteMode == "loaded-part-dependents-only-dirtied" ? new JsonArray(FakeDerived) : new JsonArray())
                    : only ? new JsonArray(FakeDerived) : new JsonArray(FakeDerived, FakeHolder);
            }
            return Value(run, fields);
        }
        var identity = firstSave ? new WriteFileIdentity(1, 8, 9) : new WriteFileIdentity(1, 2, 3);
        var saved = new WriteFileState(identity, 100, new string('c', 64));
        var witness = new
        {
            nativePath = current.Path, previousDocumentRef = prior.DocumentRef, document = current, file = saved,
            checkpointId = id, checkpointCopy = checkpoint.CopyPath,
        };
        if (_agentWriteMode != "live-save-wrong")
        {
            var witnessLeaf = firstSave ? "agent-first-save-observed.json" : "agent-live-save-observed.json";
            File.WriteAllText(Path.Combine(root, witnessLeaf), JsonSerializer.Serialize(witness, JsonSerializerOptions.Web));
        }
        fields["nativePath"] = current.Path;
        fields["nativeSha256"] = saved.Sha256;
        fields["diskBackup"] = Path.Combine(root, Path.ChangeExtension("disk-backup", NativeExtension));
        fields["savedVerificationCopy"] = Path.Combine(root, Path.ChangeExtension("verify-copy", NativeExtension));
        verification["nativeStageIndependentlyReopened"] = true;
        if (firstSave)
        {
            fields["previousDocumentRef"] = prior.DocumentRef;
            fields["documentRef"] = _agentWriteMode == "first-save-wrong" ? "document:wrong" : current.DocumentRef;
            fields["previousDestinationBackup"] = Path.Combine(root, Path.ChangeExtension("prior-destination", NativeExtension));
            verification["stateRemapVerified"] = true;
            verification["featureSketchAndBodyEvidenceMatched"] = true;
        }
        return Value(run, fields);
    }

    private const string NativeExtension = ".sldprt";

    // The referencing assembly and the part derived from the edited one, in the loaded-part fake (SPEC/11 §6.4, S6 finding 2).
    private const string FakeHolder = @"C:\Work\holder.SLDASM";
    private const string FakeDerived = @"C:\Work\derived.SLDPRT";

    // SPEC/11 §6.5 unverified-copy: no checkpoint; a copy of the live document with its record in the change's live-copy folder. A
    // first save from it compares body count and solid only and names the comparisons it skipped.
    private static ResultMessage FakeUnverifiedCopyReceipt(RunMessage run, AgentWriteActRequest act, JsonObject fields, string root)
    {
        var prior = act.Plan.Document!.Deserialize<AgentDocumentState>(JsonSerializerOptions.Web)!;
        var folder = Directory.CreateDirectory(Path.Combine(root, AgentUnverifiedCopy.Folder)).FullName;
        var copyPath = Path.Combine(folder, "copy-" + Guid.NewGuid().ToString("N") + NativeExtension);
        File.WriteAllBytes(copyPath, FakeDiskBytes);
        var copy = new AgentUnverifiedCopy(prior.DocumentRef, copyPath, FakeDiskSha256, FakeDiskBytes.Length);
        if (_agentWriteMode != "unverified-copy-no-record")
            File.WriteAllText(copyPath + AgentUnverifiedCopy.RecordSuffix, JsonSerializer.Serialize(copy, JsonSerializerOptions.Web));
        fields["unverifiedCopy"] = JsonSerializer.SerializeToNode(copy, JsonSerializerOptions.Web);
        if (act.Plan.Route == AgentWritePlan.LiveEdit)
        {
            fields["document"] = JsonSerializer.SerializeToNode(prior with { Dirty = true }, JsonSerializerOptions.Web);
            fields["verification"] = new JsonObject { ["bystandersPreserved"] = true, ["savedFilesPreserved"] = true };
            return Value(run, fields);
        }
        var current = prior with { Path = act.Plan.Destination!, Dirty = false };
        var saved = new WriteFileState(new WriteFileIdentity(1, 8, 9), 100, new string('c', 64));
        File.WriteAllText(Path.Combine(root, "agent-first-save-observed.json"), JsonSerializer.Serialize(new
        {
            nativePath = current.Path, previousDocumentRef = prior.DocumentRef, document = current, file = saved,
            checkpointId = (string?)null, checkpointCopy = (string?)null,
        }, JsonSerializerOptions.Web));
        fields["document"] = JsonSerializer.SerializeToNode(current, JsonSerializerOptions.Web);
        fields["nativePath"] = current.Path;
        fields["nativeSha256"] = saved.Sha256;
        fields["savedVerificationCopy"] = Path.Combine(root, Path.ChangeExtension("verify-copy", NativeExtension));
        fields["previousDocumentRef"] = prior.DocumentRef;
        fields["documentRef"] = current.DocumentRef;
        fields["verification"] = new JsonObject
        {
            ["bystandersPreserved"] = true, ["nativeStageIndependentlyReopened"] = true, ["stateRemapVerified"] = true,
            ["bodyCountAndSolidMatched"] = true,
            ["skippedComparisons"] = JsonSerializer.SerializeToNode(act.Plan.SkippedComparisons, JsonSerializerOptions.Web),
        };
        return Value(run, fields);
    }

    // SPEC/11 §6.6: a cleanup across changes whose proof was waived, the first artifact dirty with a change no SW-Agent job made, so
    // closing it asks. The artifacts' changes come from --fake-agent-cleanup-origins; in Guarded it refuses as the worker does.
    private static ResultMessage FakeWaivedCleanupPreflight(RunMessage run)
    {
        var scope = AgentCleanupRequest.Parse(run.Payload);
        var origins = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_cleanupOrigins!))!;
        var artifacts = scope.ArtifactRefs.Select((reference, index) => new AgentDocumentArtifact(reference, origins[reference],
            new AgentDocumentState("document:" + Guid.NewGuid().ToString("N"), "", $"Part{index + 1}", "Default", true, 3, 1, true))).ToArray();
        if (scope.Waivable is null)
            return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.PreflightFailed,
                $"'{artifacts[0].Document.Title}' was left open for you to save or close. No originating proof was recorded.")
            {
                RuleId = SafetyRules.ProofCleanupUnproven,
            }, JobTiming.Zero);
        var plan = new AgentCleanupPlan(scope, artifacts[0], artifacts.Length > 1 ? artifacts[1..] : null,
            Waivers: [new(SafetyRules.ProofCleanupUnproven, [artifacts[0].Document.Title], "No originating proof was recorded.")],
            Dispositions: [.. artifacts.Select((artifact, index) => new AgentCleanupDisposition(artifact.ArtifactRef, AgentCleanupDisposition.Unverified,
                index == 0 ? ["SolidWorks reported a change that no SW-Agent job made (first notice: a custom property change)."] : null))]);
        return Value(run, new { cleanupPlan = JsonSerializer.SerializeToNode(plan, JsonSerializerOptions.Web) });
    }

    private static ResultMessage FakeAgentFileReceipt(RunMessage run, AgentWriteActRequest act, bool wrongDestination)
    {
        var inputs = ClosedStepInputs.Read(act.Plan.Evidence["files"]!)!;
        var storage = Directory.CreateDirectory(Path.Combine(_agentBackups!, act.ChangeId)).FullName;
        var destination = act.Plan.Destination!;
        var staged = new WriteFileState(new(1, 8, 9), 120, new string('d', 64));
        var manifest = new
        {
            stage = "verified",
            changeId = act.ChangeId,
            destination = wrongDestination ? destination + ".other" : destination,
            outputDirectoryIdentity = inputs.OutputIdentity,
            backupDirectoryIdentity = new WriteFileIdentity(1, 4, 5),
            source = inputs.Source,
            sourceState = inputs.SourceState,
            sourceBackup = inputs.SourceState with { Identity = new WriteFileIdentity(1, 13, 14) },
            removesDestination = false,
            original = inputs.ExistingOutput,
            originalBackup = inputs.ExistingOutput! with { Identity = new WriteFileIdentity(1, 15, 16) },
            staged,
        };
        File.WriteAllText(Path.Combine(storage, "manifest.json"), JsonSerializer.Serialize(manifest, JsonSerializerOptions.Web));
        return Value(run, new
        {
            stage = "verified", changeId = act.ChangeId, planHash = act.PlanHash, destination,
            recoveryGuarantee = act.Plan.RecoveryGuarantee, backupDir = storage, staged,
        });
    }

    private static ClosedStepInputs FakeInputs(WritePreflightRequest scope, string leaf)
    {
        var source = new WriteFileState(new WriteFileIdentity(1, 2, 3), 100, new string('a', 64));
        if (scope.NativeEdit is not null)
            return new(scope.Targets[0], source, scope.OutputFolder, new WriteFileIdentity(1, 6, 7), leaf, source);
        var destination = new WriteFileState(new WriteFileIdentity(1, 4, 5), 200, new string('b', 64));
        return new(scope.Targets[0], source, scope.OutputFolder, new WriteFileIdentity(1, 6, 7), leaf, destination,
            _stepRestore ? FakeOutputTree(leaf, destination) : null);
    }

    private static StepRestoreInputs FakeRestoreInputs(WriteRecoveryRequest target)
    {
        var current = new WriteFileState(new WriteFileIdentity(1, 9, 10), 3, new string('d', 64));
        var archived = new WriteFileState(new WriteFileIdentity(1, 11, 12), 2, new string('e', 64));
        var plan = new StepRestorePlan(target.Instance, target.ChangeId, target.OutputFolder, target.OutputIdentity,
            target.FileName, current, archived, target.NativePart ? null : FakeOutputTree(target.FileName, current),
            NativePart: target.NativePart, ServiceOpenStep: target.ServiceOpenStep);
        return new(plan, Path.Combine(@"C:\Work\backups", target.ChangeId,
            target.NativePart ? "original-backup.sldprt" : "original-backup.step"), CurrentChanged: true);
    }

    private static ResultMessage FakeCaptureReceipt(RunMessage run, StudyCaptureActRequest approval)
    {
        var receipt = JsonSerializer.SerializeToNode(new
        {
            status = "ok",
            runFolder = approval.Plan.RunFolder,
            manifest = Path.Combine(approval.Plan.RunFolder, "capture.json"),
            captureSha256 = new string('F', 64),
            capturedPartLeaves = _captureMode == "malformed-leaves" ? AliasedPartLeaves : CapturedPartLeaves,
            manifestIdentity = new { volume = _captureMode == "malformed-identity" ? 0 : 1, low = 2, high = 3 },
            runFolderIdentity = new { volume = 1, low = 2, high = 4 },
            verification = new { originalsPreserved = true, nativeContentsMatched = true, referenceClosureVerified = true },
        })!.AsObject();
        return Value(run, receipt);
    }

    // "--fake-large-receipts": a verified export, capture, variant or recovery receipt also carries a worker log far over the
    // 20,000-character result cap (issue #18), which the bridge must read whole and no client may receive inline.
    private static ResultMessage WithWorkerLog(ResultMessage result)
    {
        if (!_largeReceipts || !result.Ok || result.Value is not { ValueKind: JsonValueKind.Object } value)
            return result;
        var body = JsonNode.Parse(value.GetRawText())!.AsObject();
        body["workerLog"] = new string('x', 30_000);
        return result with { Value = JsonSerializer.SerializeToElement(body) };
    }

    private static ResultMessage FakeVariantReceipt(RunMessage run, StudyVariantRequest approval)
    {
        var folder = Path.Combine(Path.GetDirectoryName(approval.CaptureManifest)!, "variant-" + approval.ServiceJobId.Value);
        return Value(run, new
        {
            status = "ok",
            changeId = approval.ChangeId,
            captureChangeId = approval.CaptureChangeId,
            captureJobId = approval.Input.CaptureJobId.Value,
            serviceJobId = approval.ServiceJobId.Value,
            clientId = approval.ClientId,
            studyId = approval.StudyId,
            initiatingSessionId = approval.InitiatingSessionId,
            captureSha256 = approval.Input.CaptureSha256,
            partLeaf = approval.Input.PartLeaf,
            stepPath = Path.Combine(folder, "variant.step"),
            stepSha256 = new string('D', 64),
            manifest = Path.Combine(folder, "geometry.json"),
            manifestSha256 = new string('E', 64),
        });
    }

    private static WriteOutputEntry[] FakeOutputTree(string leaf, WriteFileState selected) =>
        new WriteOutputEntry[]
        {
            new(leaf, selected.Identity, false, selected.Length, DateTime.UnixEpoch, selected.Sha256),
            new("sibling.txt", new(1, 13, 14), false, 14, DateTime.UnixEpoch, new string('f', 64)),
        }.OrderBy(entry => entry.RelativePath, StringComparer.OrdinalIgnoreCase).ToArray();

    // "--fake-paired-edit": two clean saved parts; a restore also gets the two earlier states it would put back.
    private static PairedStandaloneWritePlan FakePairedPlan(PairedStandaloneScope scope)
    {
        static WriteFileState Part(uint id) => new(new(1, id, 0), 500, new string('a', 64));
        var clean = new string('c', 64);
        PairedStandaloneCurrent[] current = [new(Part(2), .020, false, 10, clean), new(Part(3), .020, false, 11, clean)];
        PairedStandaloneDesired[]? desired = scope.PriorChangeId is null
            ? null : [new(Part(4), Part(5), .020, false, clean), new(Part(6), Part(7), .020, false, clean)];
        return new(scope, Guid.NewGuid().ToString("N"), scope.Edit.Second.Target, current, desired);
    }

    // As far as the first part: the checkpoint says it was changed and verified and the second untouched; with
    // "--fake-hang-write acting" SolidWorks then stalls.
    private static ResultMessage FakePairedAct(RunMessage run, PairedStandaloneWriteRequest act, CancellationToken cancel)
    {
        var identity = new WriteBoundaryIdentity(run.JobId, act.ChangeId, act.OwnerSessionId, act.Plan.Scope.Instance,
            Guid.ParseExact(act.Nonce, "N"), act.PlanHash);
        var transition = new WriteBoundaryRequest(identity, _workerGeneration!, Guid.NewGuid(), WriteBoundaryStage.Backup,
            WriteBoundaryStage.Acting, _boundaryDeadlineMs);
        if (!SendBoundary(transition, cancel).Committed)
            return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.PreflightFailed, "Act boundary refused."), JobTiming.Zero);
        var scope = act.Plan.Scope;
        var first = new { path = scope.Edit.First.Target, lastVerified = "expected", attempted = true,
            model = new { contentSha256 = new string('e', 64), metres = scope.Edit.First.Metres, dirty = true } };
        var second = new { path = scope.Edit.Second.Target, lastVerified = "original", attempted = false,
            model = new { contentSha256 = act.Plan.Current[1].ContentSha256, metres = act.Plan.Current[1].Metres, dirty = false } };
        var folder = Directory.CreateDirectory(Path.Combine(_agentBackups!, act.ChangeId)).FullName;
        var manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            act.ChangeId,
            act.PlanHash,
            scope.Instance,
            parts = new[]
            {
                new { first.path, act.Plan.Current[0].Disk, expectedResult = first.model },
                new { second.path, act.Plan.Current[1].Disk, expectedResult = second.model },
            },
        }, JsonSerializerOptions.Web);
        File.WriteAllBytes(Path.Combine(folder, "paired-standalone-manifest.json"), manifest);
        File.WriteAllText(Path.Combine(folder, "paired-standalone-progress.json"), JsonSerializer.Serialize(new
        {
            act.ChangeId,
            act.PlanHash,
            scope.Instance,
            manifestSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(manifest)),
            phase = "running",
            members = new object[] { first, second },
        }, JsonSerializerOptions.Web));
        if (_hangWrite == "acting")
            Thread.Sleep(120_000);
        return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.QueryFailed, "The paired edit stopped."), JobTiming.Zero);
    }

    // "--fake-loaded-restore": the two parts of the approved batch, loaded by one assembly. A retry of an interrupted restore
    // gets back the binding of the earlier parts it was asked with.
    private static ResultMessage FakeLoadedRestorePreview(RunMessage run, WriteRecoveryRequest target)
    {
        var batch = target.NativeBatch!;
        var files = batch.Files.Select((scope, index) => new WriteNativeRestoreFile(scope,
            new(new(scope.OutputIdentity.Volume, 20 + (ulong)index, 0), 500, new string('d', 64)),
            new(new(scope.OutputIdentity.Volume, 30 + (ulong)index, 0), 400, new string('e', 64)))).ToArray();
        var member = new WriteLoadedAssemblyMember(.022, new string('b', 64), 10, .020, new string('c', 64));
        var parent = new WriteLoadedAssembly(Path.Combine(target.OutputFolder, "parent.SLDASM"),
            new(new(target.OutputIdentity.Volume, 40, 0), 900, new string('a', 64)), new string('f', 64), 55, false,
            new string('9', 64), member, member, Guid.NewGuid());
        var plan = new StepRestorePlan(target.Instance, target.ChangeId, target.OutputFolder, target.OutputIdentity,
            target.FileName, files[0].Current, files[0].Archived, NativePart: true,
            NativeBatch: new(batch.PlanHash, files), LoadedAssembly: parent, LoadedPrior: target.LoadedPrior);
        var archives = files.Select(file => Path.Combine(_agentBackups!, target.ChangeId, file.Scope.FileName)).ToArray();
        return Value(run, new
        {
            summary = "Inspected the loaded assembly and its retained backups.",
            stepRestoreInputs = new StepRestoreInputs(plan, archives[0], CurrentChanged: false).ToJson(),
            nativeRestoreItems = files.Select((file, index) => new
            {
                destination = file.Scope.Destination,
                hasLaterWrite = false,
                archive = archives[index],
            }).ToArray(),
        });
    }

    // The in-place intent is on disk before anything changes; with "--fake-hang-write acting" SolidWorks then stalls.
    private static ResultMessage FakeLoadedRestoreAct(RunMessage run, WriteRestoreRequest restore, CancellationToken cancel)
    {
        var identity = new WriteBoundaryIdentity(run.JobId, restore.ChangeId, restore.OwnerSessionId, restore.Plan.Instance,
            Guid.ParseExact(restore.Nonce, "N"), restore.PlanHash);
        var transition = new WriteBoundaryRequest(identity, _workerGeneration!, Guid.NewGuid(), WriteBoundaryStage.Backup,
            WriteBoundaryStage.Acting, _boundaryDeadlineMs);
        if (!SendBoundary(transition, cancel).Committed)
            return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.PreflightFailed, "Act boundary refused."), JobTiming.Zero);
        var folder = Directory.CreateDirectory(Path.Combine(_agentBackups!, restore.ChangeId)).FullName;
        File.WriteAllText(Path.Combine(folder, "in-place-intent.json"), "{}");
        if (_hangWrite == "acting")
            Thread.Sleep(120_000);
        if (!SendBoundary(transition with { Nonce = Guid.NewGuid(), Expected = WriteBoundaryStage.Acting,
            Next = WriteBoundaryStage.Verifying }, cancel).Committed)
            return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.VerifyFailed, "Verification boundary refused."), JobTiming.Zero);
        return Value(run, new
        {
            summary = "Restored both loaded parts.",
            stage = "verified",
            changeId = restore.ChangeId,
            planHash = restore.PlanHash,
            parent = restore.Plan.LoadedAssembly!.Path,
            items = restore.Plan.NativeBatch!.Files.Select(file => new { destination = file.Scope.Destination, stage = "verified" }).ToArray(),
        });
    }

    private static ResultMessage FakeWriteAct(RunMessage run, string changeId, string owner, string nonce, string planHash,
        InstanceRef instance, string fileName, PackagedFileProvenance? package, CancellationToken cancel, string? liveTarget = null,
        CreatedPartWriteRequest? createdPart = null, FirstSaveWriteRequest? firstSave = null,
        LivePartLoadedParent? loadedParent = null)
    {
        var identity = new WriteBoundaryIdentity(run.JobId, changeId, owner, instance,
            Guid.ParseExact(nonce, "N"), _wrongApproval ? new string('c', 64) : planHash);
        var request = new WriteBoundaryRequest(identity, _workerGeneration!, Guid.NewGuid(), WriteBoundaryStage.Backup, WriteBoundaryStage.Acting, _boundaryDeadlineMs);
        if (_exitInBoundaryMs is { } exitAfter)
        {
            // A worker that stops while the bridge decides: the request is out, no reply is awaited.
            Send(request);
            Thread.Sleep(exitAfter);
            Environment.Exit(3);
        }
        if (SendBoundary(request, cancel) is { Committed: false } refusedAct)
            return Refused(refusedAct.Reason!);
        if (_duplicateBoundary && SendBoundary(request, cancel).Committed)
            return Refused("Bridge accepted a duplicate act boundary.");
        if (_stopAfterActing)
            return Refused("Worker stopped after the act began.");
        // As the worker classifies a refusal after act (JobRunner.ClassifyControlledWriteFailure, which falls through to
        // JobErrors.Classify for this exception; keep the text in step with it): the act ran, verification never started.
        if (SendBoundary(request with { Nonce = Guid.NewGuid(), Expected = WriteBoundaryStage.Acting, Next = WriteBoundaryStage.Verifying }, cancel)
            is { Committed: false } refusedVerify)
            return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.QueryFailed,
                $"WriteBoundaryRefusedException: The bridge refused the write boundary: {refusedVerify.Reason}"), JobTiming.Zero);
        if (_verifyFailure)
            return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.VerifyFailed, "Measured a bad output."), JobTiming.Zero);
        if (_verifyCrash)
            Environment.Exit(3);
        if (liveTarget is not null)
        {
            var start = loadedParent?.Stamp + (_loadedReceipt == "stale-before" ? 1 : 0);
            var delta = loadedParent is null ? (int?)null : _loadedReceipt switch
            {
                "negative" => -1,
                "overflow" => int.MaxValue,
                "zero" => 0,
                _ => 2,
            };
            string[]? dirtiedReferencing = loadedParent is not null &&
                (loadedParent.SaveFlagClear && _loadedReceipt != "missing-dirtied" || _loadedReceipt == "false-dirtied")
                ? [_loadedReceipt == "wrong-dirtied" ? @"C:\models\different.SLDASM" : loadedParent.Path] : null;
            return Value(run, new { summary = "Verified the live part.", stage = _loadedReceipt == "outside-solve" ? "partial" : "verified",
                planHash, changeId, parentBoundaryConflict = _loadedReceipt == "outside-solve" ? (bool?)true : null,
                target = liveTarget, manifestSha256 = new string('D', 64),
                automaticUndo = _livePartUndoUnavailable ? (bool?)false : null,
                parent = loadedParent?.Path, sibling = loadedParent?.SiblingPath,
                parentSaveFlag = loadedParent is null ? (bool?)null : _loadedReceipt != "false-after",
                parentSaveFlagBefore = loadedParent is null ? (bool?)null : _loadedReceipt == "false-before" || !loadedParent.SaveFlagClear,
                parentStampBefore = start,
                parentStampAfter = unchecked(start + delta + (_loadedReceipt == "wrong-delta" ? 1 : 0)),
                parentSolveStampDelta = delta,
                parentSolveProof = loadedParent is null ? null : Path.Combine(_loadedBackups!,
                    _loadedReceipt == "wrong-proof" ? "wrong-change" : changeId, "private-proof-fake.json"),
                dirtiedReferencing,
                parentDiskSha256 = loadedParent?.Disk.Sha256, siblingDiskSha256 = loadedParent?.SiblingDisk.Sha256 });
        }
        if (createdPart is not null)
            return Value(run, new { summary = "Verified the untitled document.", stage = "verified", planHash, changeId, title = createdPart.Plan.Title,
                documentKind = createdPart.Plan.Scope.DocumentKind,
                lease = createdPart.Plan.Scope.PriorLease is null ? Guid.NewGuid() : (Guid?)null,
                manifestSha256 = createdPart.Plan.Scope.PriorLease is null ? null : new string('E', 64) });
        if (firstSave is { Plan.Scope: var scope })
            return Value(run, new { summary = "Verified first-save transition.", stage = "verified", planHash, changeId,
                title = scope.Edit.Title, destination = scope.Edit.Destination, lease = Guid.NewGuid(),
                path = scope.Direction == FirstSaveDirection.RestoreUntitled ? "" : scope.Edit.Destination,
                sameWindow = scope.Direction == FirstSaveDirection.Save, manifestSha256 = new string('F', 64) });
        if (package is null)
            return Value(run, new { stage = "verified", planHash, fileName });
        return Value(run, new
        {
            stage = "verified", planHash, fileName, scriptId = package.Id,
            packageVersion = package.PackageVersion, manifestSha256 = package.ManifestSha256,
            scriptSha256 = _wrongPackagedReceipt ? null : package.ScriptSha256,
        });

        ResultMessage Refused(string reason) =>
            ResultMessage.Failure(run.JobId, new JobError(ErrorCode.PreflightFailed, reason), JobTiming.Zero);
    }

    // The worker's own broker (linked from SwAgent.Host): it waits for the bridge's decision, however late. The process ends
    // with its pipe, so a closed pipe needs no token here.
    private static WriteBoundaryAck SendBoundary(WriteBoundaryRequest request, CancellationToken cancel) =>
        Boundaries.RequestAsync(request, message => { Send(message); return true; }, cancel, CancellationToken.None)
            .GetAwaiter().GetResult();

    private static ResultMessage Query(RunMessage run, CancellationToken cancel)
    {
        var code = run.Payload.GetProperty("code").GetString()!;
        switch (code)
        {
            case "OpenDocuments().Count" when _attachWhen is not null:
                return Value(run, 0); // the study slot's own SolidWorks has nothing open
            case "holdoff":
                return HoldOff(run, cancel);
            case "OpenDocuments()" when _largeServiceRead:
                return Value(run, Enumerable.Range(0, 2000).Select(i => $"Part{i:D4}.sldprt").ToArray());
            case "OpenDocuments()" when _holdServiceRead:
                return HoldOff(run, cancel);
            case "hang":
                while (true)
                    Thread.Sleep(50);
            case "crash":
                Environment.Exit(3);
                return null!;
            case "close-pipe": // the pipe breaks and the process stays (with --fake-ignore-shutdown, the whole of it)
                _stream!.Dispose();
                Thread.Sleep(120_000);
                return null!;
            case "fault-caught": // a fault the job caught and carried on past: a successful result with the worker's warning finding
                return Value(run, QueryValue) with { Findings = [new JobFinding(JobFinding.ServerFaultCaught, "", "SolidWorks failed inside a call this job made and caught.")] };
            case "fault-in-preflight": // a fault a write path reported under its own code, with the worker's finding
                return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.PreflightFailed, "The preflight stopped."), JobTiming.Zero)
                    with { Findings = [new JobFinding(JobFinding.ServerFault, "", "SolidWorks failed inside the call (RPC_E_SERVERFAULT, 0x80010105).")] };
            case "fault": // SolidWorks failed inside the call and kept running (RPC_E_SERVERFAULT), as the real worker classifies it
                return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.SwFaulted, "SolidWorks failed inside the call (RPC_E_SERVERFAULT, 0x80010105)."), new JobTiming(0, 1, 0, 1));
            case "overflow":
                Environment.Exit(unchecked((int)0xC00000FD));
                return null!;
            default:
                if (code.StartsWith("sleep:", StringComparison.Ordinal))
                    Sleep(int.Parse(code[6..], CultureInfo.InvariantCulture), cancel);
                if (run.Payload.TryGetProperty("observeDocument", out var target))
                    return Value(run, new { result = target.GetString(), observation = FakeObservation(FakeStateToken) });
                return Value(run, QueryValue);
        }
    }

    // A read-only snippet (SPEC/11 §6.1): "refuse:<rule>" refuses a verified read with that rule; "sleep:<ms>" holds the job; a payload
    // with verification "observed" (or "auto" on an assembly target) answers as an observed read, and "save" there withholds the
    // value as a save during the read would. Anything else falls through to the generic tool answer.
    private static ResultMessage? Snippet(RunMessage run, CancellationToken cancel)
    {
        if (run.Payload.TryGetProperty("verifiedSnippet", out _))
            return null;
        var code = run.Payload.TryGetProperty("code", out var text) ? text.GetString() ?? "" : "";
        var verification = run.Payload.TryGetProperty(ReadVerifications.Field, out var field) ? field.GetString() : null;
        var targets = run.Payload.TryGetProperty("targets", out var given) ? given.EnumerateArray().Select(target => target.GetString()!).ToArray() : [];
        var observed = verification == "observed" ||
            verification == "auto" && targets.Any(target => target.EndsWith(".SLDASM", StringComparison.OrdinalIgnoreCase));
        if (observed) // as the worker does once it decides (SPEC/11 §6.1)
            Send(new PhaseMessage(run.JobId, JobPhase.Preflighting) { Observed = true });
        if (code.StartsWith("sleep:", StringComparison.Ordinal))
            Sleep(int.Parse(code[6..].Split(';')[0], CultureInfo.InvariantCulture), cancel);
        if (!observed)
        {
            if (code.StartsWith("refuse:", StringComparison.Ordinal))
                return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.PreflightFailed, "The fake verified read refused this read.")
                {
                    RuleId = code[7..],
                }, JobTiming.Zero);
            return verification is null && !code.StartsWith("sleep:", StringComparison.Ordinal) ? null : Value(run, new { components = 6 });
        }
        // A read that loses SolidWorks, with no waiver to say how it ran, and a worker that dies under one.
        if (code == "lose")
            return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.SwNotRunning, "SolidWorks went away."), JobTiming.Zero);
        if (code == "die")
            Environment.Exit(1);
        // Announced as observed, then a value with no waiver to say so.
        if (code == "nowaiver")
            return Value(run, new { components = 6 });
        var waiver = new SafetyWaiver(SafetyRules.ModeObservedRead, targets, "The fake worker read without verification.");
        if (code == "save")
            return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.VerifyFailed, "SolidWorks saved a document during the observed read.")
            {
                RuleId = SafetyRules.FloorReadSaved, Waivers = [waiver],
            }, JobTiming.Zero) with { Findings = [new("solidWorksSave", targets.FirstOrDefault() ?? "", "Saved during the read.")] };
        return Value(run, new { components = 6 }) with
        {
            Waivers = [waiver],
            Findings = [new("changedDuringJob", @"C:\Work\other.SLDPRT", "The update stamp changed during the read.")],
        };
    }

    private static readonly string FakeStateToken = "state:" + new string('a', 64);
    private const string FakeObservedDocumentRef = "document:11111111111111111111111111111111";

    private static JsonObject FakeObservation(string? token) => new()
    {
        ["documentRef"] = FakeObservedDocumentRef,
        ["configuration"] = "Default",
        ["stamp"] = token is null ? 5 : 4,
        ["dirty"] = true,
        ["stateToken"] = token,
    };

    private static ResultMessage? FakeRuleRefusal(RunMessage run)
    {
        // "drawing-holder": the worker's refusal of a part an open drawing shows (SPEC/11 §6.4 item 8), in its own words.
        if (_agentWriteMode == "drawing-holder")
            return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.PreflightFailed, "live-edit: " + DrawingHolderRefusal.Message(
                @"C:\Work\part.SLDPRT", [@"C:\Work\part.SLDDRW"],
                SafetyWaivers.Allows(AgentWriteRequest.Parse(run.Payload).Waivable, SafetyRules.ProofLiveTargetReferenced)))
            {
                RuleId = SafetyRules.ProofLiveTargetReferenced,
                NoRelaxedPath = true,
            }, JobTiming.Zero);
        if (_agentWriteMode?.Split(':', 2) is not [var kind and ("refuse" or "refuse-once" or "refuse-fixed"), var rule] ||
            kind == "refuse-once" && Interlocked.Increment(ref _ruleRefusals) > 1)
            return null;
        // "refuse-fixed:<rule>": a refusal whose rule has no relaxed path at the refusing site (SPEC/11 §2.2 item 4).
        return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.PreflightFailed, "live-edit: The fake worker refused this request.")
        {
            RuleId = rule == SafetyRules.Unclassified ? null : rule,
            NoRelaxedPath = kind == "refuse-fixed" ? true : null,
        }, JobTiming.Zero);
    }

    // SPEC/11 §2.3, as AgentWritePreflight's WaiverCollector: "waive:<rule>" continues past the rule where the request's waivable
    // set allows it and records a preflight waiver; otherwise it refuses with the rule, as a Guarded worker does. "closed-waive:<rule>"
    // does the same for a closed edit, whose plan also needs today's confirmation. A resubmission carries an earlier change's act
    // waivers into the plan.
    private static (AgentWritePlan? Plan, ResultMessage? Refusal) FakeWaivers(RunMessage run, AgentWriteRequest agent, AgentWritePlan plan)
    {
        List<SafetyWaiver> waivers = [.. plan.Waivers ?? [], .. agent.CarriedWaivers ?? []];
        if (_agentWriteMode?.Split(':', 2) is ["waive" or "closed-waive", var rule])
        {
            if (!SafetyWaivers.Allows(agent.Waivable, rule))
                return (null, ResultMessage.Failure(run.JobId, new JobError(ErrorCode.PreflightFailed,
                    $"live-edit: The fake worker met {rule}.") { RuleId = rule }, JobTiming.Zero));
            waivers.Add(new SafetyWaiver(rule, ["doc:Fixture"], $"The fixture meets {rule}; the fake worker continues down its relaxed path."));
        }
        return (plan with { Waivers = SafetyWaivers.Merge(waivers) }, null);
    }

    // SPEC/11 §2.3 item 4, as AgentWriteAct.WaiveAtAct: params.actRule names a waivable rule the act meets before its first
    // write. Waived in the plan, it passes; Auto's act waivable set records an act waiver; Ask stops with not_confirmed; Guarded
    // refuses.
    private static (SafetyWaiver[]? ActWaivers, ResultMessage? Stop) FakeActRule(RunMessage run, AgentWriteActRequest act)
    {
        if (act.Plan.Request.Params["actRule"]?.GetValue<string>() is not { } rule)
            return (null, null);
        string target = act.Plan.Request.Params["actTarget"]?.GetValue<string>() ?? "doc:Fixture";
        if (act.Plan.Waives(rule, [target]))
            return (null, null);
        var waiver = new SafetyWaiver(rule, [target], $"The act met {rule}.");
        // params.actFail: the act fails after it recorded the waiver, which goes with the failure (AgentWriteAct.Run).
        if (SafetyWaivers.Allows(act.ActWaivable, rule) && act.Plan.Request.Params["actFail"]?.GetValue<bool>() == true)
            return (null, ResultMessage.Failure(run.JobId, new JobError(ErrorCode.VerifyFailed, "The act failed after its waiver.")
            {
                Waivers = [waiver],
            }, JobTiming.Zero));
        if (SafetyWaivers.Allows(act.ActWaivable, rule))
            return ([waiver], null);
        return (null, ResultMessage.Failure(run.JobId, SafetyWaivers.Allows(act.Plan.Request.Waivable, rule)
            ? new JobError(ErrorCode.NotConfirmed, "The act stopped before its first write.") { RuleId = rule, Waivers = [waiver] }
            : new JobError(ErrorCode.PreflightFailed, $"The act met {rule}.") { RuleId = rule }, JobTiming.Zero));
    }

    private static ResultMessage WithActWaivers(ResultMessage receipt, SafetyWaiver[]? waivers)
    {
        if (waivers is null || !receipt.Ok)
            return receipt;
        var body = JsonNode.Parse(receipt.Value!.Value.GetRawText())!.AsObject();
        body["actWaivers"] = JsonSerializer.SerializeToNode(waivers, JsonSerializerOptions.Web);
        return receipt with { Value = JsonSerializer.SerializeToElement(body) };
    }

    private static ResultMessage FakeStaleState(RunMessage run, AgentWriteRequest request)
    {
        var detail = new JsonObject { ["expectedState"] = request.ExpectedState, ["observed"] = FakeObservation(null) };
        return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.PreflightFailed,
            "The measured document state is stale. Rerun sw_query with observeDocument."), JobTiming.Zero)
            with { Findings = [new("staleState", request.Targets.Single(), detail.ToJsonString())] };
    }

    private static ResultMessage HoldOff(RunMessage run, CancellationToken cancel)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (Gate)
            _releaseInput = release;
        try
        {
            if (run.OwnedStagePlan is not null)
            {
                Send(new StageMessage(run.JobId, null, "setup", 1));
                Send(new StageMessage(run.JobId, null, "saveMember", 2));
            }
            Send(new HoldOffStateMessage(run.JobId, "on", 20) { ObservedAt = DateTimeOffset.UtcNow });
            BridgeJobClock? clock;
            lock (Gate)
                clock = _bridgeJobClock;
            if (clock is null)
            {
                release.Task.WaitAsync(TimeSpan.FromSeconds(20), cancel).GetAwaiter().GetResult();
            }
            else
            {
                while (!release.Task.Wait(TimeSpan.FromMilliseconds(50), cancel))
                {
                    if (clock.LeaseExpired)
                    {
                        Send(new HoldOffStateMessage(run.JobId, "off", 0, "bridgeClockLost"));
                        return Value(run, "job continued after lease loss");
                    }
                }
            }
            Send(new HoldOffStateMessage(run.JobId, "off", 10, "release-input"));
            return Value(run, "job continued after release");
        }
        finally
        {
            lock (Gate)
                _releaseInput = null;
        }
    }

    private static void Sleep(int ms, CancellationToken cancel)
    {
        if (_ignoreCancel)
        {
            Thread.Sleep(ms);
            return;
        }
        cancel.WaitHandle.WaitOne(ms);
        cancel.ThrowIfCancellationRequested();
    }

    // SPEC/11 §7: an unrestricted act as the worker reports it: both boundaries, then a receipt. "crash" exits while acting;
    // "breach" closes a dirty bystander; "script-failed" reports the snippet's exception; "failed-changed" does both;
    // "notices-only" reports a receipt without an after-check; "crash-verifying" exits after the verification boundary;
    // "wrong-receipt" names another plan.
    private static ResultMessage FakeUnrestrictedAct(RunMessage run, UnrestrictedSnippetActRequest act, CancellationToken cancel)
    {
        var identity = new WriteBoundaryIdentity(run.JobId, act.ChangeId, act.OwnerSessionId, act.Plan.Request.Instance,
            Guid.ParseExact(act.Nonce, "N"), act.PlanHash);
        var transition = new WriteBoundaryRequest(identity, _workerGeneration!, Guid.NewGuid(), WriteBoundaryStage.Backup, WriteBoundaryStage.Acting, _boundaryDeadlineMs);
        if (!SendBoundary(transition, cancel).Committed)
            return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.PreflightFailed, "Act boundary refused."), JobTiming.Zero);
        if (_unrestrictedMode == "crash")
            Environment.Exit(3);
        if (!SendBoundary(transition with { Nonce = Guid.NewGuid(), Expected = WriteBoundaryStage.Acting, Next = WriteBoundaryStage.Verifying }, cancel).Committed)
            return ResultMessage.Failure(run.JobId, new JobError(ErrorCode.VerifyFailed, "Verification boundary refused."), JobTiming.Zero);
        if (_unrestrictedMode == "crash-verifying")
            Environment.Exit(3);
        const string bystander = @"C:\Work\bystander.SLDPRT";
        var live = @"C:\SwAgentData\backups\" + act.ChangeId + @"\live\bystander.SLDPRT";
        var reference = "document:" + new string('b', 32);
        var copies = new UnrestrictedCopies(act.ChangeId, [new(reference, "bystander.SLDPRT", bystander, live)],
            [new(bystander, @"C:\SwAgentData\backups\" + act.ChangeId + @"\disk\bystander.SLDPRT", 10, new string('d', 64), false)], false, []);
        var breach = _unrestrictedMode is "breach" or "failed-changed" or "notices-only";
        var failed = _unrestrictedMode is "script-failed" or "failed-changed";
        JsonObject Bystander() => new()
        {
            ["documentRef"] = reference, ["title"] = "bystander.SLDPRT", ["path"] = bystander,
            ["earlierState"] = new JsonObject { ["liveCopy"] = live },
        };
        var floor = Bystander();
        floor["ruleId"] = SafetyRules.FloorAskDiscardUnsaved;
        floor["message"] = "The snippet closed this document with unsaved changes.";
        var receipt = new JsonObject
        {
            ["changeId"] = act.ChangeId,
            ["planHash"] = _unrestrictedMode == "wrong-receipt" ? new string('0', 64) : act.PlanHash,
            ["route"] = UnrestrictedSnippetRequest.Route,
            ["revision"] = act.Plan.Revision,
            ["stage"] = _unrestrictedMode == "notices-only" ? "after-check-failed" : failed ? "script-failed" : "verified",
            ["result"] = 42,
            ["recoveryLevel"] = copies.RecoveryLevel,
            ["verificationLevel"] = _unrestrictedMode == "notices-only" ? "notices-only" : "reduced",
            ["copies"] = copies.ToJson(),
            ["documents"] = new JsonObject
            {
                ["saved"] = new JsonArray(), ["closed"] = breach ? new JsonArray(Bystander()) : new JsonArray(),
                ["opened"] = new JsonArray(), ["dirtied"] = new JsonArray(), ["changed"] = new JsonArray(),
            },
            ["vetoedSaves"] = breach
                ? new JsonArray(new JsonObject { ["title"] = "bystander.SLDPRT", ["call"] = "save", ["ruleId"] = SafetyRules.FloorSaveWritesBystanders })
                : new JsonArray(),
            ["floorBreached"] = breach ? new JsonArray(floor) : new JsonArray(),
        };
        if (failed)
            receipt["scriptError"] = new JsonObject { ["message"] = "InvalidOperationException: boom", ["cancelled"] = false };
        return Value(run, receipt);
    }

    private static ResultMessage Value(RunMessage run, object value) =>
        ResultMessage.Success(run.JobId, JsonSerializer.SerializeToElement(value), new JobTiming(0, 5, 1, 6));

    private static void Send(IpcMessage message)
    {
        try
        {
            _channel!.SendAsync(message).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or IpcChannelFaultedException or ObjectDisposedException)
        {
            // The bridge is gone. A fake told to ignore shutdown outlives its pipe too: it ends when it is killed.
            if (_ignoreShutdown)
                Thread.Sleep(Timeout.Infinite);
            Environment.Exit(0);
        }
    }
}
