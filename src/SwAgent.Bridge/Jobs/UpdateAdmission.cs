namespace SwAgent.Bridge.Jobs;

/// <summary>Coordinates the final app update idle check with admission of CAD work.</summary>
internal sealed class UpdateAdmission
{
    private readonly Lock _gate = new();
    private bool _closed;
    private int _entering;

    public IDisposable? Enter()
    {
        lock (_gate)
        {
            if (_closed)
                return null;
            _entering++;
            return new Lease(this, exclusive: false);
        }
    }

    public IDisposable? TryClose()
    {
        lock (_gate)
        {
            if (_closed || _entering != 0)
                return null;
            _closed = true;
            return new Lease(this, exclusive: true);
        }
    }

    private sealed class Lease(UpdateAdmission owner, bool exclusive) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            lock (owner._gate)
            {
                if (exclusive)
                    owner._closed = false;
                else
                    owner._entering--;
            }
        }
    }
}
