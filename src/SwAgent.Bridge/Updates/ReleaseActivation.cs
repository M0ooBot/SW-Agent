using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Velopack.Locators;
using SwAgent.Core;

namespace SwAgent.Bridge.Updates;

internal sealed class ReleaseActivation(string install, string data)
{
    private static readonly HttpClient Client = CreateClient();
    private const string TrialVariable = "SWAGENT_UPDATE_TRIAL";
    private string Transaction => Path.Combine(install, ".sw-agent-update");
    private string RequestPath => Path.Combine(Transaction, "request.json");

    internal static ReleaseActivation ForProduct(DataRoot data) =>
        new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), ReleaseFeed.PackageId), data.Root);

    internal static IVelopackLocator Installed => VelopackLocator.Current;

    public bool IsInstalled =>
        string.Equals(install, Installed.RootAppDir, StringComparison.OrdinalIgnoreCase) &&
        Installed.AppId == ReleaseFeed.PackageId && Installed.Channel == ReleaseFeed.Channel;

    public bool IsPending => File.Exists(RequestPath);

    public string? ReadTrial()
    {
        var token = Environment.GetEnvironmentVariable(TrialVariable);
        Environment.SetEnvironmentVariable(TrialVariable, null);
        if (!Guid.TryParseExact(token, "N", out _) || !IsPending || !IsInstalled)
            return null;
        var request = JsonSerializer.Deserialize<ActivationRequest>(File.ReadAllBytes(RequestPath));
        if (request?.Token != token || Installed.CurrentlyInstalledVersion?.ToString() != request.Version)
            return null;
        AtomicFile.Write(Path.Combine(Transaction, "trial-process"), TrialWitness(token), flushToDisk: true);
        return token;
    }

    public async Task CompleteTrialAsync(string token, BridgeHost host, IBridgeLog log, Action initialize, Action committed)
    {
        try
        {
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(57));
            await host.PipeReady.WaitAsync(startup.Token).ConfigureAwait(false);
            initialize();
            await UpdateWorkerHealth.CheckAsync(host.UserSlot, startup.Token).ConfigureAwait(false);
            if (host.Quitting)
                return;
            AtomicFile.Write(Path.Combine(Transaction, "ready"), TrialWitness(token), flushToDisk: true);
            var recoveryAt = Environment.TickCount64 + 5_000;
            var deadline = recoveryAt + 40_000;
            var requestedRecovery = false;
            while (IsPending && !host.Quitting)
            {
                if (Environment.TickCount64 >= deadline)
                    throw new TimeoutException("The verified release is still waiting for its update commit.");
                if (!requestedRecovery && Environment.TickCount64 >= recoveryAt)
                {
                    // When the approving helper died after this trial started, recovery may finalize this
                    // already-started swap. The recovery invocation has no authority to apply a package.
                    RunHelper();
                    requestedRecovery = true;
                }
                await Task.Delay(200).ConfigureAwait(false);
            }
            if (!host.Quitting)
                committed();
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or OperationCanceledException or
            Win32Exception or InvalidOperationException)
        {
            log.Event("appUpdate.trialFailed", ex.Message);
            host.RequestQuit("update startup verification failed");
        }
    }

    public AppUpdater? CreateUpdater(BridgeHost host, IBridgeLog log)
    {
        if (!IsInstalled || Installed.CurrentlyInstalledVersion is not { } version || Installed.IsPortable)
            return null;
        return new AppUpdater(new ReleaseFeed(Client, version), Path.Combine(data, "app-updates"), log, TimeProvider.System,
            host.TryReserveUpdate, Start, () => host.RequestQuit("approved application update"));
    }

    private void Start(AppRelease release, string path)
    {
        Directory.CreateDirectory(Transaction);
        if (IsPending)
            throw new InvalidOperationException("An existing application update transaction needs recovery.");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "updates", "apply-release.ps1"),
            Path.Combine(Transaction, "apply-release.ps1"), overwrite: true);
        var request = new ActivationRequest(Guid.NewGuid().ToString("N"), Environment.ProcessId,
            release.Version, path, release.Sha256, release.Size);
        AtomicFile.Write(RequestPath, JsonSerializer.SerializeToUtf8Bytes(request), flushToDisk: true);
        try
        {
            RunHelper("-Apply", "-Token", request.Token);
        }
        catch
        {
            File.Delete(RequestPath);
            throw;
        }
    }

    private void RunHelper(params string[] command)
    {
        var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var start = new ProcessStartInfo(powershell) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "RemoteSigned",
            "-File", Path.Combine(Transaction, "apply-release.ps1") }.Concat(command))
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("The application update helper did not start.");
    }

    private static byte[] TrialWitness(string token)
    {
        using var process = Process.GetCurrentProcess();
        return Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture,
            $"{token} {process.Id} {process.StartTime.ToUniversalTime().Ticks}"));
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient();
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SW-Agent-Bridge/1.0");
        return client;
    }

    private sealed record ActivationRequest(string Token, int ParentPid, string Version, string Package, string Sha256, long Size);
}
