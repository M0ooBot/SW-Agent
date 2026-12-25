using System.IO.Pipes;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Host.Connection;
using SwAgent.Host.Jobs;
using SwAgent.Host.Journal;
using SwAgent.Host.Logging;
using SwAgent.Host.Query;
using SwAgent.Host.Sta;

namespace SwAgent.Host;

/// <summary>
/// The worker's entry point (DESIGN.md §4.1): started by the bridge inside a kill-on-close job
/// object with its private pipe on the command line; never shows a window.
/// </summary>
internal static class Program
{
    private static readonly TimeSpan PipeConnectTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Runs the worker.</summary>
    /// <param name="args">The bridge's command line (<see cref="WorkerOptions"/>).</param>
    /// <returns>An <see cref="ExitCodes"/> value.</returns>
    private static int Main(string[] args)
    {
        // Dev builds have app-local interop. The packaged release resolves the machine's licensed copy.
        Release.InstalledInterop.RegisterResolver();

        if (args is [WorkerSwitches.RuntimeProbe])
        {
            // Qualify offline updates without resolving any SolidWorks types or opening a CAD session.
            QueryEnvironment.Configure();
            foreach (var dependency in new[] { "SwAgent.Core", "SwAgent.Kit", "SwAgent.Extensions", "SwAgent.Win32", "Microsoft.CodeAnalysis", "Microsoft.CodeAnalysis.CSharp" })
                _ = System.Reflection.Assembly.Load(dependency);
            return WorkerSwitches.RuntimeProbePassed;
        }

        // The compile server (SPEC/01 §8.2): a child the worker starts to compile queries out of its process.
        if (args is [Query.Server.CompileServer.Switch, .. var serverArgs])
            return Query.Server.CompileServer.RunFromCommandLine(serverArgs);

        // First thing in the worker (SPEC/01 §8.2): Regex reads its default match timeout once, the
        // first time any code uses it, and option parsing may.
        QueryEnvironment.Configure();

        WorkerOptions options;
        try
        {
            options = WorkerOptions.Parse(args, WorkerOptions.TestSwitchesAllowed);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine(WorkerOptions.Usage);
            return ExitCodes.Usage;
        }

        var dataRoot = DataRoot.ForCurrentUser(options.Instance);
        AppDomain.CurrentDomain.UnhandledException += (_, error) =>
            ExtensionJobRunner.RecordUnhandled(dataRoot.InflightDir, error.ExceptionObject);
        var log = new FileWorkerLog(dataRoot.LogsDir);
        log.Event("worker.start", $"pipe={options.PipeName} slot={options.Slot} instance={options.Instance ?? "-"} swPid={options.SwPid?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-"} recovering={options.Recovering} debug={WorkerOptions.TestSwitchesAllowed}");
        if (options.TestCrashAtStart)
        {
            log.Event("worker.testCrash", "--test-crash-at-start");
            return ExitCodes.TestCrash;
        }

        try
        {
            return Run(options, dataRoot, log);
        }
#pragma warning disable CA1031 // The last line of defence: log what killed the worker.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            log.Event("worker.failed", ex.ToString());
            return ExitCodes.Failure;
        }
    }

    private static int Run(WorkerOptions options, DataRoot dataRoot, FileWorkerLog log)
    {
        using var pipe = new NamedPipeClientStream(".", options.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            pipe.Connect(PipeConnectTimeout);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            log.Event("pipe.unavailable", $"{options.PipeName}: {ex.GetType().Name}: {ex.Message}");
            return ExitCodes.PipeUnavailable;
        }

        // The query compiler and its cache, made once (SPEC/01 §8.2); the compiler's compile server is
        // a child in a kill-on-close job of the worker's own, so it ends with the worker however the
        // worker ends (and, being started inside the bridge's job, with the bridge's job too).
        using var compiler = new QueryCompiler();
        using var queries = new QueryCache(compiler)
        {
            TimeScriptCalls = () => !File.Exists(dataRoot.ScriptCallTimingOffPath),
            ScriptCallsLog = line => log.Event("script.calls", line),
        };
        var time = TimeProvider.System;
        using var sta = new StaRunner("SwAgent SolidWorks STA", new ComMessageFilter(heartbeat: new HeartbeatSignal(time)));
        // The slot's instance choice holds from here: before the first ranking, bind or replay (SPEC/02 §4.1).
        var selection = new SelectionState(new InstanceSelection(options.Selection))
        {
            StudyPeerScopePath = options.Slot == SlotId.User ? dataRoot.StudyPeerScopePath : null,
        };
        var probes = new ProbeFacts();
        using var connection = new SolidWorksConnection(sta, new SolidWorksFinder(log, selection, probes), options.SwPid, log);
        var services = new WorkerServices(
            sta,
            connection,
            new InstanceStateProvider(dataRoot, log, time, slot: options.Slot),
            ReadTools.Create(options.TestSleepJob),
            log,
            time,
            dataRoot,
            KitVersion(),
            options.TestDelayOpen)
        {
            Queries = queries,
            WorkerGeneration = options.PipeName,
            WriteCapabilities = options.Slot == SlotId.User
                ? [WriteCapabilities.ClosedStep, WriteCapabilities.ClosedStepRestore, WriteCapabilities.ClosedStepRecovery,
                    AgentWriteRequest.Capability, AgentDocumentTools.Capability, AgentDiskRestoreRequest.Capability, AgentWriteRequest.StatePreconditionCapability,
                    UnrestrictedSnippetRequest.Capability,
                    AgentWriteRequest.CreatedPartPreferencesCapability, AgentWriteRequest.CreatedPartBatchCapability,
                    AgentWritePlan.LiveAssemblyEdit, AgentWritePlan.CreateAssemblyCapability, AgentWritePlan.FirstSaveSet,
                    AgentWritePlan.FirstSaveSetEquationCurves, AgentWritePlan.LiveAssemblyEditEquationCurves,
                    WriteCapabilities.PackageStepDryRun, WriteCapabilities.PackagedStepExport, WriteCapabilities.PackagedStepImport, WriteCapabilities.PackagedNativeClosedPart,
                    WriteCapabilities.PackagedNativeFeature,
                    WriteCapabilities.ClosedStepPreferences, WriteCapabilities.NativeClosedPart,
                    WriteCapabilities.NativeClosedPartBatch, WriteCapabilities.NativePartClosure, WriteCapabilities.ScopedFileScripts,
                    WriteCapabilities.DocumentWriteInspection, WriteCapabilities.OpenStepSource, StudyCaptureRecoveryRequest.Capability,
                    ReadVerifications.ObservedReadCapability,
                    StudyCaptureActRequest.Capability,
#if !DEBUG || OPEN_PART_VERSION_UPGRADE_CANDIDATE
                    OpenPartVersionUpgrade.Capability,
#endif
#if PAIRED_STANDALONE_CANDIDATE
                    PairedStandaloneScope.Capability,
#endif
#if LIVE_PART_WRITE_CANDIDATE
                    LivePartWriteScope.Capability, LivePartWriteScope.SaveCapability,
#elif LIVE_PART_WRITE_RELEASE
                    LivePartWriteScope.Capability,
#if LIVE_PART_SAVE_RELEASE
                    LivePartWriteScope.SaveCapability,
#endif
#endif
#if !DEBUG || LOADED_ASSEMBLY_RESTORE_CANDIDATE
                    WriteCapabilities.LoadedAssemblyRestore,
#endif
#if LIVE_PART_WRITE_RELEASE || LOADED_CHILD_WRITE_CANDIDATE
                    LivePartWriteScope.LoadedChildCapability,
#endif
#if CREATED_PART_WRITE_CANDIDATE
                    CreatedPartWriteScope.Capability,
#endif
#if CREATED_DOCUMENT_TYPE_WRITE_CANDIDATE
                    CreatedPartWriteScope.OtherTypesCapability,
#endif
#if !DEBUG
                    CreatedPartWriteScope.QualifiedAssemblyCapability,
                    CreatedPartWriteScope.QualifiedPartCapability,
                    CreatedPartWriteScope.QualifiedDrawingCapability,
#endif
#if !DEBUG || FIRST_SAVE_WRITE_CANDIDATE
                    FirstSaveWriteScope.Capability,
#endif
#if !DEBUG || FIRST_SAVE_OVERWRITE_CANDIDATE
                    FirstSaveWriteScope.OverwriteCapability,
                    FirstSaveWriteScope.ResumeCapability,
#endif
#if !DEBUG || CLOSED_RECIPE_PORT_CANDIDATE || OPEN_PART_VERSION_UPGRADE_CANDIDATE
                    WriteCapabilities.PackagedNativeUpgrade,
#endif
#if !DEBUG || CLOSED_RECIPE_PORT_CANDIDATE || OPEN_CONFIGURATION_SPLIT_CANDIDATE
                    ConfigurationSplitInspection.WriteCapability,
#endif
#if !DEBUG || OPEN_CONFIGURATION_SPLIT_CANDIDATE
                    ConfigurationSplitInspection.OpenWriteCapability,
#endif
                ] : [StudyVariantRequest.Capability, StudyVariantRequest.RecoveryCapability],
            TestDelayWork = options.TestDelayWork,
            Recovering = options.Recovering,
            RecoveringInstance = options.RecoveringInstance,
            PinnedPid = options.SwPid,
            Slot = options.Slot,
            Selection = selection,
            Probes = probes,
            Scan = new InstanceScanSources(),
            TestFeaturesAllowed = WorkerOptions.TestSwitchesAllowed,
        };
        return new WorkerHost(services).RunAsync(pipe, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>The Kit version (its assembly version, <c>SwAgentKitVersion</c>), as major.minor.patch.</summary>
    internal static string KitVersion() =>
        typeof(Kit).Assembly.GetName().Version?.ToString(3) ?? throw new InvalidOperationException("SwAgent.Kit has no assembly version.");
}
