using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace SwAgent.Shim.Tests.Support;

/// <summary>
/// The JIT-built shim (copied next to the tests by the project reference) started as a process with
/// redirected stdio, as an MCP client starts it. Killed on dispose if still running.
/// </summary>
internal sealed class ShimProcess : IAsyncDisposable
{
    private readonly Process _process;
    private readonly StringBuilder _stderr = new();

    private ShimProcess(Process process)
    {
        _process = process;
    }

    /// <summary>The shim executable next to the test assembly.</summary>
    public static string ExePath { get; } = Path.Combine(AppContext.BaseDirectory, "SwAgent.Shim.exe");

    /// <summary>The agent's side of the shim's stdin.</summary>
    public Stream Stdin => _process.StandardInput.BaseStream;

    /// <summary>The agent's side of the shim's stdout.</summary>
    public Stream Stdout => _process.StandardOutput.BaseStream;

    /// <summary>What the shim wrote to stderr so far.</summary>
    public string Stderr
    {
        get
        {
            lock (_stderr)
                return _stderr.ToString();
        }
    }

    /// <summary>Starts the shim.</summary>
    /// <param name="args">Its command line.</param>
    /// <returns>The running shim.</returns>
    public static ShimProcess Start(params string[] args)
    {
        if (!File.Exists(ExePath))
            throw new FileNotFoundException("The shim was not copied next to the tests.", ExePath);
        var start = new ProcessStartInfo(ExePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args)
            start.ArgumentList.Add(arg);

        var process = new Process { StartInfo = start };
        var shim = new ShimProcess(process);
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null)
                return;
            lock (shim._stderr)
                shim._stderr.AppendLine(e.Data);
        };
        process.Start();
        process.BeginErrorReadLine();
        return shim;
    }

    /// <summary>Sends one JSON-RPC line.</summary>
    public Task SendAsync(string json, CancellationToken cancellationToken) =>
        StreamText.WriteAsync(Stdin, json + "\n", cancellationToken);

    /// <summary>Reads one answer line as JSON.</summary>
    public async Task<JsonElement> ReadJsonAsync(CancellationToken cancellationToken)
    {
        var line = await StreamText.ReadLineAsync(Stdout, cancellationToken)
            ?? throw new EndOfStreamException("The shim closed stdout. Its stderr: " + Stderr);
        using var document = JsonDocument.Parse(line);
        return document.RootElement.Clone();
    }

    /// <summary>Closes the shim's stdin, as a client does when it ends the session.</summary>
    public void CloseStdin() => _process.StandardInput.Close();

    /// <summary>Waits for the shim to exit.</summary>
    /// <returns>Its exit code.</returns>
    public async Task<int> WaitForExitAsync(CancellationToken cancellationToken)
    {
        await _process.WaitForExitAsync(cancellationToken);
        return _process.ExitCode;
    }

    public async ValueTask DisposeAsync()
    {
        if (!_process.HasExited)
        {
            _process.Kill();
            await _process.WaitForExitAsync();
        }
        _process.Dispose();
    }
}
