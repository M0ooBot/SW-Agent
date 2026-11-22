using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using Microsoft.Win32;
using SwAgent.Bridge.Updates;
using SwAgent.Bridge.Tools;
using SwAgent.Core;
using Velopack;
using MessageBox = System.Windows.MessageBox;

namespace SwAgent.Bridge.Release;

/// <summary>Velopack owns the application directory. The data root holds all durable application state.</summary>
internal static class ReleaseLifecycle
{
    private static readonly string Assets = Path.Combine(AppContext.BaseDirectory, "release-assets");
    private static bool _firstRun;

    internal static bool IsPackaged => File.Exists(Path.Combine(Assets, "release-lifecycle.ps1"));

    internal static bool IsInstalled(DataRoot root)
    {
        var current = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            ReleaseFeed.PackageId, "current", "SwAgent.Bridge.exe");
        return IsPackaged && ReleaseActivation.ForProduct(root).IsInstalled && !ReleaseActivation.Installed.IsPortable &&
            string.Equals(Environment.ProcessPath, current, StringComparison.OrdinalIgnoreCase);
    }

    internal static string? BundledKnowledge => IsPackaged ? Path.Combine(Assets, "knowledge.zip") : null;

    internal static VelopackApp CreateVelopackApp() => VelopackApp.Build()
        .SetAutoApplyOnStartup(false)
        .OnAfterInstallFastCallback(_ => RunInstallHook())
        .OnBeforeUninstallFastCallback(_ => RunUninstallHook())
        .OnFirstRun(_ => _firstRun = true);

    internal static string[] WithFirstRunSetup(string[] args) =>
        _firstRun && args.Length == 0 ? ["--first-run-agent-setup"] : args;

    // Call before the bridge mutex. A running dev bridge owns it and must be closed by the user,
    // allowing pending confirmations and SolidWorks work to follow the ordinary Quit flow.
    internal static bool ConfirmMigration(BridgeOptions options, DataRoot root, out bool migrate)
    {
        migrate = false;
        if (!IsPackaged || !HasUnmigratedDev(root))
            return true;
        if (options.StartedByTask || options.TestHeadless)
            return false;
        if (!File.Exists(Path.Combine(Assets, "migration-enabled")))
        {
            MessageBox.Show("A standard SW-Agent development installation already owns your startup and agent setup. " +
                "This release candidate has development migration disabled pending qualification. Your development installation is still available.",
                "SW-Agent", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        migrate = MessageBox.Show("Move this user's SW-Agent startup to the packaged release? " +
            "Your existing agent setup, history and recovery files stay in place. " +
            "Before choosing Yes, close the development tray with Quit and finish any SolidWorks work.",
            "Move SW-Agent development installation", MessageBoxButton.YesNo, MessageBoxImage.Question,
            MessageBoxResult.No) == MessageBoxResult.Yes;
        return migrate;
    }

    internal static void RecoverInterruptedStartup(DataRoot root)
    {
        if (IsInstalled(root) && File.Exists(Path.Combine(root.CacheDir, "release-startup.json")))
            RunLifecycleScript(root, "Recover", migrate: false);
    }

    internal static void Prepare(DataRoot root, bool migrate, string? updateTrial = null)
    {
        if (!IsInstalled(root))
            return;
        var marker = ProvisionedPath(root);
        var state = AppContext.BaseDirectory + "|" + BridgeVersions.Current().Bridge;
        RunLifecycleScript(root, "Install", migrate, updateTrial);
        if (migrate && DevBridgeFingerprint() is { } fingerprint)
            WriteMarker(MigrationPath(root), fingerprint);
        if (updateTrial is null)
            WriteMarker(marker, state);
    }

    private static bool HasUnmigratedDev(DataRoot root)
    {
        var run = ReadRun();
        if (ReleaseOwnsRun(root, run) || DevBridgeFingerprint() is not { } fingerprint)
            return false;
        // Uninstall leaves parked development binaries intact. An active Run entry always takes
        // priority over a historical fingerprint, including after the same dev version is rebuilt.
        var migration = MigrationPath(root);
        return run is not null || !File.Exists(migration) || File.ReadAllText(migration) != fingerprint;
    }

    private static string? DevBridgeFingerprint()
    {
        var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SwAgent", "app", "SwAgent.Bridge.exe");
        if (!File.Exists(executable))
            return null;
        using var file = File.OpenRead(executable);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    private static string? ReadRun()
    {
        using var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        return run?.GetValue("SwAgent") as string;
    }

    private static bool ReleaseOwnsRun(DataRoot root, string? run)
    {
        var launcher = Path.Combine(root.BinDir, "start-release.ps1");
        var argument = launcher.Any(char.IsWhiteSpace) ? $"\"{launcher}\"" : launcher;
        return string.Equals(run,
            $"\"{WindowsPowerShell()}\" -WindowStyle Hidden -NoProfile -NonInteractive -ExecutionPolicy Bypass -File {argument}",
            StringComparison.OrdinalIgnoreCase);
    }

    private static string WindowsPowerShell() => Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    private static string ProvisionedPath(DataRoot root) => Path.Combine(root.CacheDir, "release-provisioned");

    private static string MigrationPath(DataRoot root) => Path.Combine(root.CacheDir, "release-migrated");

    private static void WriteMarker(string path, string value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var pending = path + ".new";
        File.WriteAllText(pending, value);
        File.Move(pending, path, overwrite: true);
    }

    private static void RunInstallHook()
    {
        var root = DataRoot.ForCurrentUser(null);
        if (!IsInstalled(root))
            return;
        // The normal first run repeats this if the short installer hook was interrupted.
        WithHookLog(root, "install", () =>
        {
            if (!HasUnmigratedDev(root))
                Prepare(root, migrate: false);
        });
    }

    private static void RunUninstallHook()
    {
        var root = DataRoot.ForCurrentUser(null);
        if (!IsInstalled(root))
            return;
        WithHookLog(root, "uninstall", () =>
        {
            RunLifecycleScript(root, "Uninstall", migrate: false);
        });
    }

    private static void WithHookLog(DataRoot root, string name, Action action)
    {
        var log = new FileBridgeLog(root.LogsDir);
        try
        {
            action();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            log.Event("release." + name + "Failed", ex.Message);
        }
    }

    private static void RunLifecycleScript(DataRoot root, string action, bool migrate, string? updateTrial = null)
    {
        var info = new ProcessStartInfo
        {
            FileName = WindowsPowerShell(),
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardError = true,
        };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
            Path.Combine(Assets, "release-lifecycle.ps1"), "-Action", action, "-Bridge", Environment.ProcessPath!,
            "-DataRoot", root.Root })
            info.ArgumentList.Add(arg);
        if (migrate)
            info.ArgumentList.Add("-MigrateDev");
        if (updateTrial is not null)
        {
            info.ArgumentList.Add("-UpdateTrial");
            info.ArgumentList.Add("-TrialToken");
            info.ArgumentList.Add(updateTrial);
        }
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Windows PowerShell did not start.");
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(20_000))
        {
            process.Kill(entireProcessTree: true);
            throw new IOException($"Release startup configuration ({action}) timed out.");
        }
        if (process.ExitCode != 0)
            throw new IOException($"Release startup configuration ({action}) failed: {error.GetAwaiter().GetResult().Trim()}");
    }
}
