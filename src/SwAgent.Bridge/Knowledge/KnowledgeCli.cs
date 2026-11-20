using System.IO;
using SwAgent.Core;

namespace SwAgent.Bridge.Knowledge;

/// <summary>
/// The knowledge CLI modes (SPEC/03 §13.5): <c>--install-pinned-knowledge</c> and, in Debug builds,
/// <c>--install-knowledge-zip &lt;zip&gt;</c>, each with an optional <c>--instance</c>. They run before the bridge's
/// single-instance mutex (like <c>--write-tools-json</c>), so they work beside a running bridge: the knowledge lock orders
/// them with its operations, waited for up to 5 minutes. Exit 0 on success or nothing to do; 1 with the reason on
/// standard error.
/// </summary>
internal static class KnowledgeCli
{
    /// <summary>Runs the mode the options name.</summary>
    /// <param name="options">The command line.</param>
    /// <returns>The exit code.</returns>
    public static int Run(BridgeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var dataRoot = DataRoot.ForCurrentUser(options.Instance);
        var log = new FileBridgeLog(dataRoot.LogsDir);
        var outcome = Task.Run(() => RunAsync(options, dataRoot, log)).GetAwaiter().GetResult();
        var command = options.GeneratePlugin ? "--generate-plugin" : options.InstallPinnedKnowledge ? "--install-pinned-knowledge" : "--install-knowledge-zip";
        log.Event("knowledge.cli", $"{command}: {outcome.Kind}: {outcome.Text}");
        if (outcome.Kind is KnowledgeOutcomeKind.Installed or KnowledgeOutcomeKind.NothingToDo)
        {
            Console.Out.WriteLine(outcome.Text);
            return 0;
        }
        Console.Error.WriteLine(outcome.Text);
        return 1;
    }

    private static async Task<KnowledgeOutcome> RunAsync(BridgeOptions options, DataRoot dataRoot, IBridgeLog log)
    {
        var updaterOptions = KnowledgeUpdaterOptions.ForBridge(options) with { LockWait = KnowledgeLock.CliWait, Cli = true };
        using var service = KnowledgeService.ForProduct(dataRoot);
        var updater = new KnowledgeUpdater(dataRoot, updaterOptions, service, log, TimeProvider.System);
        await using (updater.ConfigureAwait(false))
        {
            if (options.GeneratePlugin)
                return await updater.GeneratePluginAsync().ConfigureAwait(false);
            if (options.InstallKnowledgeZipPath is { } zip)
                return await updater.InstallZipAsync(Path.GetFullPath(zip)).ConfigureAwait(false);
            if (updaterOptions.Source is null)
                return new KnowledgeOutcome(KnowledgeOutcomeKind.NoSource, "this test instance has no knowledge source; use --install-knowledge-zip, or --test-knowledge-feed");
            return await updater.InstallPinnedAsync().ConfigureAwait(false);
        }
    }
}
