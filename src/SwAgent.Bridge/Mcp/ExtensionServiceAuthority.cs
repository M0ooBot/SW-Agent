using System.Security.Cryptography;

namespace SwAgent.Bridge.Mcp;

/// <summary>Ephemeral proof that a pipe belongs to a process the bridge started.</summary>
internal sealed class ExtensionServiceAuthority
{
    internal ExtensionServiceAuthority(ServiceGrants grants) => Grants = grants;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, ExtensionServiceLaunch> _launches = new(StringComparer.Ordinal);
    private ServiceGrants Grants { get; }

    internal ExtensionServiceLaunch Begin(string extension, string service)
    {
        lock (_gate)
        {
            var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            var launch = new ExtensionServiceLaunch(extension, service, token);
            _launches.Add(token, launch);
            return launch;
        }
    }

    internal ExtensionServiceLaunch? Connect(Guid connection, string service, string token)
    {
        lock (_gate)
        {
            if (!_launches.TryGetValue(token, out var launch) || launch.Service != service || !launch.TryConnect(connection))
                return null;
            return launch;
        }
    }

    internal void End(ExtensionServiceLaunch launch)
    {
        lock (_gate)
            if (!_launches.Remove(launch.Token))
                return;

        // Do not hold the authority lock while invoking grant admission code.
        if (launch.End() is { } connection)
            Grants.Disconnect(connection);
        launch.Dispose();
    }
}

internal sealed class ExtensionServiceLaunch : IDisposable
{
    private readonly Lock _gate = new();
    private TaskCompletionSource<Guid?> _connected = NewConnection();
    private readonly CancellationTokenSource _stopped = new();
    private bool _ended;

    internal ExtensionServiceLaunch(string extension, string service, string token)
    {
        Extension = extension;
        Service = service;
        Token = token;
        Stopping = _stopped.Token;
    }

    internal string Extension { get; }
    internal string Service { get; }
    internal string Token { get; }
    internal CancellationToken Stopping { get; }

    internal bool IsConnected(Guid id)
    {
        lock (_gate)
            return !_ended && _connected.Task.IsCompletedSuccessfully && _connected.Task.Result == id;
    }

    internal Task<Guid?> WaitAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
            return _connected.Task.WaitAsync(cancellationToken);
    }

    internal bool TryConnect(Guid id)
    {
        lock (_gate)
            return !_ended && _connected.TrySetResult(id);
    }

    internal void Disconnect(Guid id)
    {
        lock (_gate)
            if (!_ended && _connected.Task.IsCompletedSuccessfully && _connected.Task.Result == id)
                _connected = NewConnection();
    }

    internal Guid? End()
    {
        Guid? connection;
        lock (_gate)
        {
            _ended = true;
            _connected.TrySetResult(null);
            connection = _connected.Task.Result;
        }
        _stopped.Cancel();
        return connection;
    }

    public void Dispose() => _stopped.Dispose();

    private static TaskCompletionSource<Guid?> NewConnection() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
