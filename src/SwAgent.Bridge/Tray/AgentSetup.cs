using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace SwAgent.Bridge.Tray;

internal sealed record AgentSetupTarget(string Client, string? Distro);
internal sealed record AgentSetupDiscovery(AgentSetupTarget[] Targets, string[] Issues);
internal sealed record AgentSetupResult(string Client, string? Distro, bool Succeeded, string Detail);

/// <summary>Runs native client registration using the dev installer helpers.</summary>
internal sealed class AgentSetup(string? instance)
{
    public Task<AgentSetupDiscovery> DiscoverAsync(CancellationToken cancellationToken) =>
        RunAsync<AgentSetupDiscovery>("Discover", cancellationToken: cancellationToken);

    public Task<AgentSetupResult[]> ApplyAsync(string action, AgentSetupTarget[] targets) =>
        RunAsync<AgentSetupResult[]>(action, targets);

    private async Task<T> RunAsync<T>(string action, AgentSetupTarget[]? targets = null,
        CancellationToken cancellationToken = default)
    {
        var script = Path.Combine(AppContext.BaseDirectory, "agent-setup", "agent-setup.ps1");
        var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var start = new ProcessStartInfo(powershell)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "RemoteSigned", "-File", script, "-Action", action })
            start.ArgumentList.Add(argument);
        if (instance is not null)
        {
            start.ArgumentList.Add("-Instance");
            start.ArgumentList.Add(instance);
        }

        using var process = Process.Start(start) ?? throw new IOException("Could not start agent setup.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(targets is null
            ? TimeSpan.FromSeconds(45)
            : TimeSpan.FromMinutes(7 + 2 * targets.Length));
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            if (targets is not null)
                await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(targets)).ConfigureAwait(false);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var details = await error.ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new IOException(string.IsNullOrWhiteSpace(details) ? $"Agent setup exited with code {process.ExitCode}." : details.Trim());
            return JsonSerializer.Deserialize<T>(await output.ConfigureAwait(false))
                ?? throw new IOException("Agent setup returned an empty result.");
        }
        catch (OperationCanceledException ex)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException(targets is null
                ? "Agent discovery timed out. Check again to retry discovery."
                : "Agent setup timed out. Retry the selected targets to complete any interrupted registration.", ex);
        }
    }
}
