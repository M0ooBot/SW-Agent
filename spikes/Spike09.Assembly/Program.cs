using System.Diagnostics;
using Microsoft.Win32;
using SwAgent.Spikes;
using SwAgent.Spikes.Spike09;

if (args is ["--read-identities", var pid, var input, var output])
    return await IdentityChild.Run(int.Parse(pid, System.Globalization.CultureInfo.InvariantCulture), input, output);

string? checkpointReceipt = null;
string? checkpointReceiptHash = null;
bool validateCheckpointOnly = false;
bool preloadCheckpointParts = false;
if (args is [var replayMode, var receipt, var digest, .. var replayArguments] &&
    replayMode is "--reopen-qualified-checkpoint" or "--validate-qualified-checkpoint")
{
    checkpointReceipt = receipt;
    checkpointReceiptHash = digest;
    validateCheckpointOnly = replayMode == "--validate-qualified-checkpoint";
    args = replayArguments;
    if (args is ["--preload-checkpoint-parts", .. var afterPreload])
    {
        preloadCheckpointParts = true;
        args = afterPreload;
    }
}

string? fixturePath = null;
string fixtureState = "clean";
string camMode = "default";
bool generateFixture = false;
bool diagnoseMates = false;
if (args is [var fixtureMode, var fixture, .. var following] &&
    fixtureMode is "--open-qualification-fixture" or "--generate-qualification-fixture")
{
    generateFixture = fixtureMode == "--generate-qualification-fixture";
    fixturePath = fixture;
    args = following;
    if (args is ["--fixture-state", var state, .. var remaining])
    {
        fixtureState = state is "clean" or "busy" or "unprotected" or "suppressed" or "lightweight" or "virtual" or "virtual-saved" ? state :
            throw new ArgumentException("Choose clean, busy, unprotected, suppressed, lightweight virtual or virtual-saved for the qualification fixture state.");
        args = remaining;
    }
    if (args is ["--cam-mode", var requestedCamMode, .. var afterCam])
    {
        if (fixtureState != "lightweight" || requestedCamMode != "active")
            throw new ArgumentException("CAM mode requires an active-CAM lightweight qualification fixture.");
        camMode = requestedCamMode;
        args = afterCam;
    }
    if (args is ["--diagnose-mates", .. var afterDiagnostics])
    {
        diagnoseMates = true;
        args = afterDiagnostics;
    }
}

var policy = ForeignInstancePolicy.Refuse;
(int Pid, long StartTicks)? allowedExisting = null;
if (args is ["--run-beside", var generation, .. var remainingArgs])
{
    if (generation.Split('@') is not [var rawPid, var rawTicks] || !int.TryParse(rawPid, out int existingPid) ||
        !long.TryParse(rawTicks, out long existingTicks) || existingPid <= 0 || existingTicks <= 0)
        throw new ArgumentException("Use --run-beside PID@UTC-start-ticks for the exact authorized existing process.");
    allowedExisting = (existingPid, existingTicks);
    policy = ForeignInstancePolicy.RunBesideConfirmedByUser;
    args = remainingArgs;
}

if (args.Length == 0 || args.Contains("--help", StringComparer.Ordinal))
{
    Console.WriteLine("Spike09.Assembly [--run-beside PID@UTC-start-ticks] [--revision MAJOR.MINOR.BUILD] 2024|2026 [1,2,3,4,5,6,7 or 8 for lock lifetime]");
    return 0;
}

string? requestedRevision = null;
if (args is ["--revision", var revision, .. var yearAndCases])
{
    requestedRevision = revision;
    args = yearAndCases;
}
if (args.Length == 0)
    throw new ArgumentException("Select SolidWorks 2024 or 2026.");

var (version, historicalRevision) = args[0] switch
{
    "2024" => (SwVersion.Sw2024, "32.5.0"),
    "2026" => (SwVersion.Sw2026, "34.1.1"),
    _ => throw new ArgumentException("Use 2024 or 2026."),
};
var expected = requestedRevision ?? historicalRevision;
if (!Version.TryParse(expected, out var parsed) || parsed.Major != SwInstalls.Major(version) ||
    parsed.Build < 0 || parsed.Revision >= 0 || parsed.ToString(3) != expected)
    throw new ArgumentException("Use an exact three-part revision matching the selected SolidWorks year.");
var cases = args.Length == 1
    ? Enumerable.Range(1, 7).ToArray()
    : args[1].Split(',').Select(value => int.Parse(value, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
if (args.Length > 2 || cases.Any(number => number is < 1 or > 8) || cases.Distinct().Count() != cases.Length)
    throw new ArgumentException("Specify unique experiment numbers from 1 to 8.");

string runId = SpikePaths.NewRunId("spike09");
string folder = SpikePaths.FixturesFolder(runId);
string runFolder = SpikePaths.RunFolder(runId);
Directory.CreateDirectory(runFolder);
using var log = new JsonLog("spike09").To(Console.Out).ToFile(Path.Combine(runFolder, "spike09.jsonl"));
using var cancelled = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    if (cancelled.IsCancellationRequested) return;
    e.Cancel = true;
    cancelled.Cancel();
};
using var sta = new Sta("spike09-sta", log, TimeSpan.FromSeconds(10));
SwSession? session = null;
int failures = 0;
try
{
    var checkpoint = checkpointReceipt is null ? null :
        QualificationFixture.ReadCheckpointReplay(checkpointReceipt, checkpointReceiptHash!, version, expected);
    if (validateCheckpointOnly)
    {
        log.Event("checkpointReplay.bindingVerified", new { checkpoint!.Case, checkpoint.ChangeId, checkpoint.Copy, expected });
        return 0;
    }
    session = await SwSession.Start(sta, log, policy, runId, version, registeredExecutable: RegisteredExecutable(version),
        allowedExisting: allowedExisting, ct: cancelled.Token, gracefulOnly: true);
    if (session.Revision != expected)
        throw new InvalidOperationException($"Expected revision {expected}. Owned PID {session.Pid} reported {session.Revision}.");

    if (checkpoint is not null)
    {
        await QualificationFixture.ReopenCheckpoint(session, log, checkpoint, preloadCheckpointParts, cancelled.Token);
        return 0;
    }

    if (fixturePath is not null)
    {
        await QualificationFixture.Run(session, log, fixturePath, fixtureState, runFolder, generateFixture, diagnoseMates,
            allowedExisting, camMode, cancelled.Token);
        return 0;
    }

    foreach (int number in cases)
    {
        cancelled.Token.ThrowIfCancellationRequested();
        if (await session.ReadForeignDocuments(TimeSpan.FromSeconds(20)) is not { Count: 0 })
            throw new InvalidOperationException("The owned session has unknown or foreign documents.");
        string trial = Path.Combine(folder, $"case-{number}");
        Directory.CreateDirectory(trial);
        var experiment = new Experiment(session, log, trial);
        log.Event("case.begin", new { number, trial, session.Revision });
        try
        {
            var run = experiment.Run(number);
            if (number == 5) await run; // The hold-off case bounds fixture setup, act, and restoration separately.
            else await run.WaitAsync(TimeSpan.FromMinutes(3));
            log.Event("case.done", new { number });
        }
        catch (Exception ex) when (ex is not (TimeoutException or OperationCanceledException or RestoreFailedException))
        {
            failures++;
            log.Event("case.failed", new { number, error = ex.ToString() });
        }
        if (await session.ReadForeignDocuments(TimeSpan.FromSeconds(20)) is not { Count: 0 })
            throw new InvalidOperationException("Cannot close fixture documents while foreign documents may be open.");
        await session.Run(experiment.CloseFixtures).WaitAsync(TimeSpan.FromSeconds(30));
    }
    return failures == 0 ? 0 : 1;
}
catch (OperationCanceledException)
{
    log.Event("run.cancelled");
    return 130;
}
catch (Exception ex)
{
    log.Event("run.failed", new { error = ex.ToString() });
    return 1;
}
finally
{
    if (session is not null) await session.Stop();
    Console.Error.WriteLine(SessionReport.LeftRunning(runId, log));
}

static string RegisteredExecutable(SwVersion version)
{
    // Match Smoke's 64-bit registry lookup and verify the registered binary before launch.
    string key = $@"SOFTWARE\SolidWorks\SOLIDWORKS {(int)version}\Setup";
    using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
    using var setup = machine.OpenSubKey(key);
    if (setup?.GetValue("SolidWorks Folder") is not string folder || !Path.IsPathFullyQualified(folder))
        throw new InvalidOperationException($@"No absolute SolidWorks Folder in HKLM\{key}.");
    string executable = Path.Combine(folder, "SLDWORKS.exe");
    if (!File.Exists(executable))
        throw new FileNotFoundException("The registered SolidWorks executable is missing.", executable);
    var file = FileVersionInfo.GetVersionInfo(executable);
    if (file.FileMajorPart != SwInstalls.Major(version))
        throw new InvalidOperationException($"Unexpected registered SolidWorks executable version {file.FileVersion}.");
    return executable;
}
