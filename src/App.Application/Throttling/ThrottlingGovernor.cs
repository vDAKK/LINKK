using System.Collections.Concurrent;

namespace LINKK.Application.Throttling;

/// <summary>
/// Per-tenant token bucket. Each tenant gets its own slot budget. On 429 the bucket
/// is paused for the duration suggested by Retry-After, and the steady-state rate
/// is decreased; sustained successes slowly re-grow it.
/// </summary>
public sealed class ThrottlingGovernor : IThrottlingGovernor, IDisposable
{
    private readonly ConcurrentDictionary<string, TenantBucket> _buckets = new();
    private readonly int _initialRequestsPerSecond;
    private bool _disposed;

    public ThrottlingGovernor(int initialRequestsPerSecond = 10)
    {
        _initialRequestsPerSecond = initialRequestsPerSecond;
    }

    public async Task WaitForSlotAsync(string tenantKey, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var bucket = _buckets.GetOrAdd(tenantKey, _ => new TenantBucket(_initialRequestsPerSecond));
        await bucket.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public void NotifyThrottled(string tenantKey, TimeSpan retryAfter)
    {
        if (_buckets.TryGetValue(tenantKey, out var bucket))
        {
            bucket.PauseFor(retryAfter);
        }
    }

    public void NotifySuccess(string tenantKey)
    {
        if (_buckets.TryGetValue(tenantKey, out var bucket))
        {
            bucket.NotifySuccess();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        foreach (var bucket in _buckets.Values)
        {
            bucket.Dispose();
        }
    }

    private sealed class TenantBucket : IDisposable
    {
        private readonly SemaphoreSlim _semaphore = new(1, 1);
        private readonly Lock _stateLock = new();
        private double _rateRps;
        private int _consecutiveSuccesses;
        private DateTimeOffset _pausedUntil = DateTimeOffset.MinValue;
        private bool _disposed;

        public TenantBucket(double initialRequestsPerSecond)
        {
            _rateRps = Math.Max(0.1, initialRequestsPerSecond);
        }

        public async Task WaitAsync(CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                TimeSpan delay;
                lock (_stateLock)
                {
                    var now = DateTimeOffset.UtcNow;
                    delay = _pausedUntil > now ? _pausedUntil - now : TimeSpan.Zero;
                    if (delay <= TimeSpan.Zero)
                    {
                        delay = TimeSpan.FromSeconds(1.0 / _rateRps);
                    }
                }
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                _semaphore.Release();
            }
        }

        public void PauseFor(TimeSpan retryAfter)
        {
            lock (_stateLock)
            {
                _pausedUntil = DateTimeOffset.UtcNow + retryAfter;
                _rateRps = Math.Max(0.5, _rateRps * 0.5);
                _consecutiveSuccesses = 0;
            }
        }

        public void NotifySuccess()
        {
            lock (_stateLock)
            {
                _consecutiveSuccesses++;
                if (_consecutiveSuccesses >= 50)
                {
                    _rateRps = Math.Min(_rateRps * 1.1, 50.0);
                    _consecutiveSuccesses = 0;
                }
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _semaphore.Dispose();
        }
    }
}
