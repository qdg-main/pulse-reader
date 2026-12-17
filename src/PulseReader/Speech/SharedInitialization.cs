namespace PulseReader.Speech;

// The service owns the load. Individual utterances may stop waiting without
// cancelling shared work or leaving a failed task cached for the next read.
internal sealed class SharedInitialization<T>(Func<CancellationToken, Task<T>> load) : IDisposable
{
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private Task<T>? _task;
    private bool _disposed;

    internal Task<T> GetAsync(CancellationToken request)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            request.ThrowIfCancellationRequested();
            if (_task is null || _task.IsCanceled || _task.IsFaulted)
            {
                _task = load(_lifetime.Token);
                // A cancelled waiter may leave no one to observe a late failure.
                _ = _task.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            return _task.WaitAsync(request);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
