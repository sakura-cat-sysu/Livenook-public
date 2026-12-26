namespace Livenook.Core.Media;

/// <summary>Single-reader policy, accessed only under the byte queue's lock.</summary>
public sealed class RebufferPolicy
{
    private long? _sampleStart;
    private long _sampleBytes;
    private double _bytesPerMs;
    private long? _emptySince;
    private long? _lastGap;
    private int _targetMs;
    private long _deadline;

    public void OnWrite(long now, int count)
    {
        _sampleStart ??= now;
        _sampleBytes += count;
        var elapsed = now - _sampleStart.Value;
        if (elapsed < 2000)
        {
            return;
        }

        var rate = (double)_sampleBytes / elapsed;
        _bytesPerMs = _bytesPerMs == 0 ? rate : 0.75 * _bytesPerMs + 0.25 * rate;
        _sampleBytes = 0;
        _sampleStart = now;
    }

    public int WaitMilliseconds(long now, int buffered, int capacity)
    {
        if (buffered == 0)
        {
            _emptySince ??= now;
            return Timeout.Infinite;
        }

        // Don't add startup latency or delay every short gap between FLV tags.
        if (_emptySince is long empty && now - empty >= 850 && _bytesPerMs > 0)
        {
            _targetMs = _lastGap is long last && now - last < 30000 ? Math.Min(2000, _targetMs + 500) : 650;
            _lastGap = now;
            _deadline = now + _targetMs;
        }
        _emptySince = null;
        if (now >= _deadline || buffered >= Math.Min(capacity * 0.75, _targetMs * _bytesPerMs))
        {
            _deadline = 0;
            return 0;
        }
        return (int)(_deadline - now);
    }
}
