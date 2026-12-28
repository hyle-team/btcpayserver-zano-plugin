using System;
using System.Threading;
using System.Threading.Tasks;

namespace BTCPayServer.Plugins.Zano.Services;

// One call for everybody who asks at the same time, and its result again for those who ask within the time after it. The call belongs to none
// of them: a caller who gives up ends only his own waiting.
internal sealed class SharedCall<T>(Func<Task<T>> call, TimeSpan reuse, TimeProvider time)
{
    private readonly object _lock = new();
    private Task<T> _last;
    private long _ended;

    public Task<T> GetAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (_last is null || (_last.IsCompleted && time.GetElapsedTime(Volatile.Read(ref _ended)) >= reuse))
            {
                _last = RunAsync();
            }
            return _last.WaitAsync(cancellationToken);
        }
    }

    private async Task<T> RunAsync()
    {
        try
        {
            return await call();
        }
        finally
        {
            Volatile.Write(ref _ended, time.GetTimestamp());
        }
    }
}