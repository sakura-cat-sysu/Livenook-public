namespace Livenook.Core.Media;

/// <summary>
/// Thread-safe bounded ring buffer bridging an async pipe reader and a blocking native
/// MediaInput.Read callback. Applies backpressure when full and wakes blocked readers
/// immediately on data arrival, EOF, cancellation, or fatal error.
/// </summary>
public sealed class BoundedByteQueue
{
    private readonly byte[] _buffer;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _spaceAvailable = new(0, int.MaxValue);
    private readonly RebufferPolicy? _rebuffer;
    private int _head;
    private int _tail;
    private int _count;
    private bool _completed;
    private bool _cancelled;
    private bool _faulted;

    public BoundedByteQueue(int capacity = 1024 * 1024, bool adaptive = false)
    {
        if (capacity < 4096)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Capacity must be at least 4096 bytes.");
        }

        _buffer = new byte[capacity];
        _rebuffer = adaptive ? new RebufferPolicy() : null;
    }

    public int Capacity => _buffer.Length;

    public int BufferedBytes
    {
        get
        {
            lock (_gate)
            {
                return _count;
            }
        }
    }

    /// <summary>
    /// Writes all bytes from <paramref name="data"/> into the ring buffer, awaiting free space
    /// if full so backpressure propagates to the upstream pipe.
    /// Returns false if cancelled, faulted, or completed before finishing.
    /// </summary>
    public async ValueTask<bool> WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < data.Length)
        {
            var needWait = false;
            lock (_gate)
            {
                if (_cancelled || _faulted || _completed)
                {
                    return false;
                }

                var free = _buffer.Length - _count;
                if (free == 0)
                {
                    needWait = true;
                }
                else
                {
                    var toCopy = Math.Min(free, data.Length - offset);
                    var firstPart = Math.Min(toCopy, _buffer.Length - _tail);
                    data.Span.Slice(offset, firstPart).CopyTo(_buffer.AsSpan(_tail, firstPart));
                    var secondPart = toCopy - firstPart;
                    if (secondPart > 0)
                    {
                        data.Span.Slice(offset + firstPart, secondPart).CopyTo(_buffer.AsSpan(0, secondPart));
                    }

                    _tail = (_tail + toCopy) % _buffer.Length;
                    _count += toCopy;
                    _rebuffer?.OnWrite(Environment.TickCount64, toCopy);
                    offset += toCopy;
                    Monitor.PulseAll(_gate);
                }
            }

            if (needWait)
            {
                try
                {
                    await _spaceAvailable.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
                catch (ObjectDisposedException)
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Blocking read for native media callbacks (e.g. libVLC MediaInput.Read).
    /// Returns &gt; 0 bytes copied, 0 on clean EOF, or -1 on cancellation / fatal error.
    /// </summary>
    public int ReadBlocking(Span<byte> destination)
    {
        if (destination.IsEmpty)
        {
            return 0;
        }

        int copied;

        lock (_gate)
        {
            while (true)
            {
                if (_cancelled || _faulted)
                {
                    return -1;
                }

                if (!_completed && _rebuffer is not null)
                {
                    var wait = _rebuffer.WaitMilliseconds(Environment.TickCount64, _count, _buffer.Length);
                    if (wait != 0)
                    {
                        Monitor.Wait(_gate, wait);
                        continue;
                    }
                }

                if (_count > 0)
                {
                    copied = Math.Min(_count, destination.Length);
                    var firstPart = Math.Min(copied, _buffer.Length - _head);
                    _buffer.AsSpan(_head, firstPart).CopyTo(destination[..firstPart]);
                    var secondPart = copied - firstPart;
                    if (secondPart > 0)
                    {
                        _buffer.AsSpan(0, secondPart).CopyTo(destination.Slice(firstPart, secondPart));
                    }

                    _head = (_head + copied) % _buffer.Length;
                    _count -= copied;
                    break;
                }

                if (_completed)
                {
                    return 0;
                }

                Monitor.Wait(_gate);
            }
        }

        // Only a successful read reaches here, so at least one byte of space is available.
        SignalWriterSafe();
        return copied;
    }

    public void Complete() => SetTerminalFlag(ref _completed);

    public void Cancel() => SetTerminalFlag(ref _cancelled);

    public void Fault() => SetTerminalFlag(ref _faulted);

    private void SetTerminalFlag(ref bool flag)
    {
        lock (_gate)
        {
            if (flag)
            {
                return;
            }

            flag = true;
            Monitor.PulseAll(_gate);
        }

        SignalWriterSafe();
    }

    private void SignalWriterSafe()
    {
        try
        {
            if (_spaceAvailable.CurrentCount == 0)
            {
                _spaceAvailable.Release();
            }
        }
        catch (SemaphoreFullException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
