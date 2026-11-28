using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows.Threading;
using SwAgent.Core;
using SwAgent.Core.Ipc;

namespace SwAgent.Bridge.Tray;

internal sealed record DesktopNoticeAction(string Label, Func<Task<bool>> Invoke);

internal sealed class DesktopNotifications : IDisposable
{
    private const string SchemePrefix = "sw-agent-notice";
    private const string ActivationHost = "activate";
    private readonly string _pipe;
    private readonly string _scheme;
    private readonly string _appId;
    private readonly string _appName;
    private readonly IBridgeLog _log;
    private readonly Dispatcher _dispatcher;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly NotificationActions _actions = new(TimeProvider.System);
    private readonly Channel<Message> _outbox = Channel.CreateBounded<Message>(new BoundedChannelOptions(64)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.Wait,
    });

    public DesktopNotifications(string? instance, string appName, IBridgeLog log, Dispatcher dispatcher)
    {
        _pipe = PipeName(instance);
        _scheme = SchemePrefix + InstanceName.Suffix(instance);
        _appId = instance is null ? "SwAgent.Bridge" : "SwAgent.Bridge." + instance;
        _appName = appName;
        _log = log;
        _dispatcher = dispatcher;
        var cancellationToken = _lifetime.Token;
        _ = ReceiveAsync(cancellationToken);
        _ = SendAsync(cancellationToken);
    }

    public void Show(string title, string body, string? button = null, Func<Task<bool>>? action = null)
        => Enqueue(title, body, action, button, []);

    public void ShowActions(string title, string body, Func<Task<bool>> activate, params DesktopNoticeAction[] actions)
        => Enqueue(title, body, activate, null, [.. actions.Select(action =>
            new MessageButton(action.Label, _actions.Add(action.Invoke).ToString("N")))]);

    private void Enqueue(string title, string body, Func<Task<bool>>? action, string? button, MessageButton[] buttons)
    {
        var token = action is null ? Guid.NewGuid() : _actions.Add(action);
        var exe = Path.Combine(AppContext.BaseDirectory, "SwAgent.Bridge.exe");
        if (_outbox.Writer.TryWrite(new Message(_appId, _appName, _scheme, exe, token.ToString("N"), Text(title), Text(body), button, buttons)))
            _log.Event("tray.toast", $"{token:N} {title} · {body}");
        else
            _log.Event("tray.toastFailed", $"Notification queue is full: {title}");
    }

    private static string Text(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes())
            builder.Append(Rune.IsControl(rune) ? " " : rune.ToString());
        return builder.ToString();
    }

    public void Dispose()
    {
        _outbox.Writer.TryComplete();
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    internal static int Activate(string uri) => ActivateAsync(uri).GetAwaiter().GetResult();

    private static async Task<int> ActivateAsync(string uri)
    {
        if (!TryParseActivation(uri, out var instance, out var token))
            return 2;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await using var pipe = new NamedPipeClientStream(".", PipeName(instance), PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
            await pipe.WriteAsync(token.ToByteArray(), timeout.Token).ConfigureAwait(false);
            var response = new byte[1];
            await pipe.ReadExactlyAsync(response, timeout.Token).ConfigureAwait(false);
            return response[0] == 1 ? 0 : 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return 1;
        }
    }

    internal static bool TryParseActivation(string value, out string? instance, out Guid token)
    {
        instance = null;
        token = Guid.Empty;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Host != ActivationHost || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            uri.UserInfo.Length != 0 || !uri.IsDefaultPort || uri.AbsolutePath.Length != 33)
            return false;
        if (uri.Scheme != SchemePrefix)
        {
            if (!uri.Scheme.StartsWith(SchemePrefix + "-", StringComparison.Ordinal))
                return false;
            instance = uri.Scheme[(SchemePrefix.Length + 1)..];
            if (!InstanceName.IsValid(instance))
                return false;
        }
        return Guid.TryParseExact(uri.AbsolutePath.AsSpan(1), "N", out token);
    }

    private async Task ReceiveAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var pipe = new NamedPipeServerStream(_pipe, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
            while (!cancellationToken.IsCancellationRequested)
            {
                await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var bytes = new byte[16];
                    using var read = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    read.CancelAfter(TimeSpan.FromSeconds(2));
                    await pipe.ReadExactlyAsync(bytes, read.Token).ConfigureAwait(false);
                    var token = new Guid(bytes);
                    var action = _actions.Take(token);
                    if (action is not null)
                        _ = _dispatcher.BeginInvoke(() => _ = RunActionAsync(token, action));
                    else
                        _log.Event("tray.toastStale", token.ToString("N"));
                    await pipe.WriteAsync(new byte[] { action is null ? (byte)0 : (byte)1 }, read.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException)
                {
                    // A client that disconnected early cannot affect the next activation.
                }
                finally { pipe.Disconnect(); }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Event("tray.toastReceiverFailed", ex.Message);
        }
    }

    private async Task RunActionAsync(Guid token, Func<Task<bool>> action)
    {
        try
        {
            var applied = await action().ConfigureAwait(true);
            _log.Event(applied ? "tray.toastAction" : "tray.toastStale", token.ToString("N"));
        }
#pragma warning disable CA1031 // An operating-system activation cannot end the tray dispatcher.
        catch (Exception ex) { _log.Event("tray.toastActionFailed", ex.Message); }
#pragma warning restore CA1031
    }

    private async Task SendAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var message in _outbox.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                try { await SendAsync(message, cancellationToken).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or TimeoutException)
                {
                    _log.Event("tray.toastFailed", ex.Message);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private static async Task SendAsync(Message message, CancellationToken lifetime)
    {
        var script = Path.Combine(AppContext.BaseDirectory, "notifications", "show-toast.ps1");
        var exe = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var start = new ProcessStartInfo(exe)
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
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "RemoteSigned", "-File", script })
            start.ArgumentList.Add(arg);

        using var process = Process.Start(start) ?? throw new IOException("Could not start Windows notification sender.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.StandardInput.WriteAsync(JsonSerializer.Serialize(message).AsMemory(), timeout.Token).ConfigureAwait(false);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            _ = await output.ConfigureAwait(false);
            var diagnostics = await error.ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new IOException("Windows notification could not be shown. " + diagnostics.Trim());
        }
        catch (OperationCanceledException ex)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            if (lifetime.IsCancellationRequested)
                throw;
            throw new TimeoutException("Windows notification sender timed out.", ex);
        }
    }

    private static string PipeName(string? instance) => Endpoints.AgentPipeName(CurrentUser.Sid(), instance) + ".notifications";

    private sealed record Message(string AppId, string AppName, string Scheme, string BridgeExe, string Token,
        string Title, string Body, string? Button, MessageButton[] Buttons);

    private sealed record MessageButton(string Label, string Token);
}
