using LibVLCSharp.Shared;
using Livenook.Core.Abstractions;

namespace Livenook.Platform;

/// <summary>
/// Serialized libVLC 3.x playback controller for Windows.
/// Enforces deterministic stop ordering: invalidate generation -> cancel pipe/MediaInput
/// (waking Read with -1) -> serialize MediaPlayer.Stop() -> dispose Media &amp; PipeMediaInput.
/// </summary>
public sealed class VlcPlayback : IPlayback
{
    private static readonly string[] BaseVlcOptions =
    [
        "--ignore-config",
        "--no-video-title-show",
        "--no-osd",
        "--no-snapshot-preview",
        "--file-caching=550",
        "--no-metadata-network-access",
        "--no-plugins-cache",
        "--quiet",
    ];

    private static int _coreInitialized;

    private readonly SemaphoreSlim _serialLock = new(1, 1);
    private readonly object _cancelGate = new();

    private LibVLC? _libVlc;
    private MediaPlayer? _player;
    private Media? _activeMedia;
    private PipeMediaInput? _activePipeInput;
    private CancellationTokenSource? _activeConnectCts;

    private long _generation;
    private int _volume = 65;
    private bool _muted;
    private bool _disposed;

    public static void EnsureLibVlcCoreInitialized()
    {
        if (Interlocked.Exchange(ref _coreInitialized, 1) == 0)
        {
            LibVLCSharp.Shared.Core.Initialize();
        }
    }

    public MediaPlayer Initialize(IEnumerable<string>? swapChainOptions = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_player is not null)
        {
            return _player;
        }

        EnsureLibVlcCoreInitialized();
        var args = swapChainOptions is null
            ? BaseVlcOptions
            : BaseVlcOptions.Concat(swapChainOptions).ToArray();

        _libVlc = new LibVLC(args);
        var player = new MediaPlayer(_libVlc);
        ApplySound(player);
        _player = player;
        return player;
    }

    public async Task<bool> StartAsync(string pipeName, CancellationToken cancellationToken = default)
    {
        var gen = InvalidateAndCancelPending();
        var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_cancelGate)
        {
            if (gen != Interlocked.Read(ref _generation) || _disposed)
            {
                connectCts.Dispose();
                return false;
            }

            _activeConnectCts = connectCts;
        }

        PipeMediaInput? pipeInput = null;
        try
        {
            pipeInput = await PipeMediaInput.ConnectAsync(
                pipeName,
                PipeMediaInput.DefaultBufferCapacity,
                PipeMediaInput.DefaultConnectTimeoutMs,
                connectCts.Token
            ).ConfigureAwait(false);

            if (gen != Interlocked.Read(ref _generation) || _disposed)
            {
                return false;
            }

            // Even an immediately connected pipe must never run native Stop/Play on the UI thread.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            await _serialLock.WaitAsync(connectCts.Token).ConfigureAwait(false);
            try
            {
                if (gen != Interlocked.Read(ref _generation) || _disposed || _libVlc is null || _player is null)
                {
                    return false;
                }

                StopCoreLocked();
                var media = new Media(_libVlc, pipeInput);
                lock (_cancelGate)
                {
                    if (gen != _generation || _disposed)
                    {
                        media.Dispose();
                        return false;
                    }
                    _activePipeInput = pipeInput;
                    pipeInput = null; // StopCoreLocked now owns disposal, including startup failure.
                }

                return PlayLocked(_player, media);
            }
            finally
            {
                _serialLock.Release();
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException or ArgumentException or ObjectDisposedException)
        {
            // Both cancellation and a failed pipe connection leave playback unstarted.
            return false;
        }
        finally
        {
            lock (_cancelGate)
            {
                if (ReferenceEquals(_activeConnectCts, connectCts))
                {
                    _activeConnectCts = null;
                }
            }

            connectCts.Dispose();
            pipeInput?.Dispose();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        var gen = InvalidateAndCancelPending();
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        await _serialLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (gen == Interlocked.Read(ref _generation))
            {
                StopCoreLocked();
            }
        }
        finally
        {
            _serialLock.Release();
        }
    }

    public async Task SetPausedAsync(bool paused, CancellationToken cancellationToken = default)
    {
        await _serialLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_player is not null && _activeMedia is not null)
            {
                _player.SetPause(paused);
            }
        }
        finally
        {
            _serialLock.Release();
        }
    }

    public async Task SetSoundAsync(int volume, bool muted, CancellationToken cancellationToken = default)
    {
        var clamped = Math.Clamp(volume, 0, 100);
        await _serialLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _volume = clamped;
            _muted = muted;
            if (_player is not null)
            {
                ApplySound(_player);
            }
        }
        finally
        {
            _serialLock.Release();
        }
    }

    public async Task<PlaybackStats?> GetStatsAsync(CancellationToken cancellationToken = default)
    {
        await _serialLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_player is null || _activeMedia is null)
            {
                return null;
            }

            uint width = 0;
            uint height = 0;
            _player.Size(0, ref width, ref height);
            var state = _player.State;
            var input = _activePipeInput;
            return new PlaybackStats(
                width, height, state == VLCState.Error, _player.Time,
                input?.ReceivedBytes ?? 0, input?.BufferedBytes ?? 0,
                input?.IsClosed ?? true, state == VLCState.Ended
            );
        }
        finally
        {
            _serialLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        InvalidateAndCancelPending();

        await _serialLock.WaitAsync().ConfigureAwait(false);
        try
        {
            StopCoreLocked();
            _player?.Dispose();
            _player = null;
            _libVlc?.Dispose();
            _libVlc = null;
        }
        finally
        {
            _serialLock.Release();
        }

        _serialLock.Dispose();
    }

    private long InvalidateAndCancelPending()
    {
        lock (_cancelGate)
        {
            var nextGen = Interlocked.Increment(ref _generation);
            try
            {
                _activeConnectCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            // Wake any VLC thread blocked inside MediaInput.Read() BEFORE acquiring _serialLock / Stop().
            _activePipeInput?.Cancel();
            return nextGen;
        }
    }

    private void ApplySound(MediaPlayer player)
    {
        player.Volume = _muted ? 0 : _volume;
        player.Mute = _muted;
    }

    private bool PlayLocked(MediaPlayer player, Media media)
    {
        _activeMedia = media;
        var started = false;
        try
        {
            ApplySound(player);
            started = player.Play(media);
            return started;
        }
        finally
        {
            if (!started)
            {
                StopCoreLocked();
            }
        }
    }

    private void StopCoreLocked()
    {
        PipeMediaInput? pipeToDispose;
        lock (_cancelGate)
        {
            pipeToDispose = _activePipeInput;
            _activePipeInput = null;
        }

        pipeToDispose?.Cancel();
        if (_activeMedia is null && pipeToDispose is null)
        {
            return;
        }

        if (_player is not null)
        {
            try
            {
                _player.Stop();
            }
            catch
            {
            }

            try
            {
                _player.Media = null;
            }
            catch
            {
            }
        }

        if (_activeMedia is not null)
        {
            try
            {
                _activeMedia.Dispose();
            }
            catch
            {
            }

            _activeMedia = null;
        }

        if (pipeToDispose is not null)
        {
            try
            {
                pipeToDispose.Dispose();
            }
            catch
            {
                // Best-effort cleanup of native libVLC MediaInput wrapper during teardown.
            }
        }
    }
}
