using System.IO.Pipes;
using System.Runtime.InteropServices;
using LibVLCSharp.Shared;
using Livenook.Core.Media;
using Livenook.Core.Protocol;

namespace Livenook.Platform;

/// <summary>
/// LibVLC MediaInput reading from a local Windows Named Pipe (\\.\pipe\Livenook-&lt;24hex&gt;)
/// through a bounded ring buffer with deterministic cancellation before MediaPlayer.Stop().
/// </summary>
public sealed class PipeMediaInput : MediaInput
{
    public const int DefaultBufferCapacity = 4 * 1024 * 1024;
    public const int DefaultConnectTimeoutMs = 12000;

    private readonly NamedPipeClientStream _pipe;
    private readonly BoundedByteQueue _queue;
    private readonly CancellationTokenSource _cts = new();
    private readonly byte[] _readScratch = new byte[65536];
    private readonly object _lifecycleLock = new();

    private Task? _readerTask;
    private int _cancelled;
    private int _disposed;
    private long _received;

    public long ReceivedBytes => Interlocked.Read(ref _received);
    public int BufferedBytes => _queue.BufferedBytes;
    public bool IsClosed => _readerTask?.IsCompleted == true;

    private PipeMediaInput(NamedPipeClientStream pipe, int bufferCapacity)
    {
        _pipe = pipe;
        _queue = new BoundedByteQueue(bufferCapacity, adaptive: true);
        CanSeek = false;
    }

    public static async Task<PipeMediaInput> ConnectAsync(
        string pipeHex,
        int bufferCapacity = DefaultBufferCapacity,
        int connectTimeoutMs = DefaultConnectTimeoutMs,
        CancellationToken cancellationToken = default
    )
    {
        if (string.IsNullOrEmpty(pipeHex) || !ProtocolContracts.PipeNameRegex.IsMatch(pipeHex))
        {
            throw new ArgumentException("Pipe name must be 24 lowercase hex characters.", nameof(pipeHex));
        }

        // Restrict strictly to local machine "." and the Livenook- prefix.
        var pipe = new NamedPipeClientStream(
            ".",
            "Livenook-" + pipeHex,
            PipeDirection.In,
            PipeOptions.Asynchronous
        );

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(connectTimeoutMs);
            await pipe.ConnectAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch
        {
            pipe.Dispose();
            throw;
        }

        var input = new PipeMediaInput(pipe, bufferCapacity);
        input.StartBackgroundReader();
        return input;
    }

    public void StartBackgroundReader()
    {
        lock (_lifecycleLock)
        {
            if (_readerTask is not null || Volatile.Read(ref _cancelled) != 0)
            {
                return;
            }

            _readerTask = Task.Run(PumpPipeAsync);
        }
    }

    public override bool Open(out ulong size)
    {
        size = ulong.MaxValue;
        if (Volatile.Read(ref _cancelled) != 0 || Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        StartBackgroundReader();
        return true;
    }

    public override int Read(IntPtr buf, uint len)
    {
        if (len == 0)
        {
            return 0;
        }

        try
        {
            var toRequest = (int)Math.Min(len, (uint)_readScratch.Length);
            var n = _queue.ReadBlocking(_readScratch.AsSpan(0, toRequest));
            if (n > 0)
            {
                Marshal.Copy(_readScratch, 0, buf, n);
            }

            return n;
        }
        catch
        {
            return -1;
        }
    }

    public override bool Seek(ulong offset) => false;

    public override void Close()
    {
        Cancel();
    }

    /// <summary>
    /// Idempotently cancels both the pipe reader and any thread blocked in Read(),
    /// causing Read() to return -1 immediately so MediaPlayer.Stop() will never deadlock.
    /// </summary>
    public void Cancel()
    {
        if (Interlocked.Exchange(ref _cancelled, 1) != 0)
        {
            return;
        }

        _queue.Cancel();
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            _pipe.Dispose();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Cancel();
        if (disposing)
        {
            try
            {
                _readerTask?.Wait(300);
            }
            catch (Exception ex) when (ex is AggregateException or ObjectDisposedException)
            {
            }

            try
            {
                _pipe.Dispose();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
            }

            _cts.Dispose();
        }

        base.Dispose(disposing);
    }

    private async Task PumpPipeAsync()
    {
        var buffer = new byte[32768];
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var read = await _pipe.ReadAsync(buffer.AsMemory(), _cts.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    _queue.Complete();
                    return;
                }

                Interlocked.Add(ref _received, read);
                var wrote = await _queue.WriteAsync(buffer.AsMemory(0, read), _cts.Token).ConfigureAwait(false);
                if (!wrote)
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            _queue.Cancel();
        }
        catch (ObjectDisposedException)
        {
            _queue.Cancel();
        }
        catch (IOException)
        {
            // Upstream closed or broke pipe mid-stream.
            if (Volatile.Read(ref _cancelled) != 0)
            {
                _queue.Cancel();
            }
            else
            {
                _queue.Complete();
            }
        }
        catch
        {
            _queue.Fault();
        }
    }
}
