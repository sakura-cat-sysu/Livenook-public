using Livenook.Core.Abstractions;
using Livenook.Core.Protocol;

namespace Livenook.Core.Session;

public sealed partial class RoomSessionController
{
    public const double SlowFrameThresholdSeconds = 12.0;
    public const double SeekHoldSeconds = 1.2;
    public const long DefaultStepSeekMs = 10_000;

    private TimeSpan _mediaStartMonotonic;
    private TimeSpan _statusHoldUntil;
    private TimeSpan _lastProgress;
    private TimeSpan _lastInput;
    private long _receivedBytes;
    private long _lastSourceMs;
    private bool _slowNoticeShown;
    private int _recoveries;
    private int _pollInFlight;
    private string _pipeName = string.Empty;

    // Playback & audio state.
    public bool IsWelcomeVisible { get; private set; } = true;

    public bool IsVideoVisible => !IsWelcomeVisible;

    public bool IsActiveMedia { get; private set; }

    public bool IsAwaitingFirstFrame { get; private set; }

    public bool IsDirectPlayback { get; private set; }

    public bool IsPaused { get; private set; }

    public bool CanPause { get; private set; }

    public int Volume => IsMuted ? 0 : RememberedVolume;

    public int RememberedVolume { get; private set; }

    public bool IsMuted { get; private set; }

    public uint DecodedWidth { get; private set; }

    public uint DecodedHeight { get; private set; }

    public long MediaOffsetMs { get; private set; }

    public long? LastDecodedMs { get; private set; }

    // Timeline & FLV timeshift state.
    public bool FollowingLive { get; private set; } = true;

    // Pausing live FLV stops the clock following the edge, but keeps existing danmaku frozen.
    public bool IsReplayMode { get; private set; }

    public bool TimelineEnded { get; private set; }

    public bool IsDraggingTimeline { get; private set; }

    public long BeginTimeMs { get; private set; }

    public long EndTimeMs { get; private set; }

    public long CurrentTimeMs { get; private set; }

    public double TimelineFraction { get; private set; }

    public string PositionText { get; private set; } = "未播放";

    public string HistoryText { get; private set; } = "可回看 00:00";

    public string LiveButtonText { get; private set; } = "回到直播";

    public bool CanSeek { get; private set; }

    public bool CanReturnToLive { get; private set; }

    public bool IsLiveButtonHighlighted => CanReturnToLive && (!FollowingLive || TimelineEnded);

    public bool IsLiveDotPulsing =>
        (IsActiveMedia && !IsPaused && !TimelineEnded && FollowingLive)
        || IsAwaitingFirstFrame
        || IsBusy;

    private void ResetPlaybackState()
    {
        _recoveries = 0;
        _pipeName = string.Empty;
        IsWelcomeVisible = true;
        IsActiveMedia = false;
        IsAwaitingFirstFrame = false;
        IsDirectPlayback = false;
        IsPaused = false;
        CanPause = false;
        DecodedWidth = 0;
        DecodedHeight = 0;
        MediaOffsetMs = 0;
        LastDecodedMs = null;

        ResetTimelineControls();
        BeginTimeMs = 0;
        EndTimeMs = 0;
        CurrentTimeMs = 0;
        PositionText = "未播放";
        HistoryText = "可回看 00:00";
    }

    private void ResetTimelineControls()
    {
        FollowingLive = true;
        IsReplayMode = false;
        TimelineEnded = false;
        IsDraggingTimeline = false;
        _statusHoldUntil = TimeSpan.Zero;
        TimelineFraction = 0.0;
        LiveButtonText = "回到直播";
        CanSeek = false;
        CanReturnToLive = false;
    }

    private void HandleRawEvent()
    {
        IsDirectPlayback = true;
        ResetTimelineControls();
        HistoryText = "该格式不支持回看";
        PositionText = IsPaused ? "已暂停" : "直播中";
        NotifyStateChanged();
    }

    private void HandleMediaEvent(Guid sessionId, BridgeEvent ev)
    {
        if (InputLink?.Address == CurrentInput)
        {
            LinkErrorText = string.Empty;
        }

        if (!ev.TryParseMedia(out var media) || media is null)
        {
            return;
        }

        FollowingLive = !media.IsArchive;
        IsReplayMode = media.IsArchive;
        DecodedWidth = 0;
        DecodedHeight = 0;
        UpdateQualityTooltip();
        MediaOffsetMs = media.OffsetMs;
        if (media.IsArchive)
        {
            CurrentTimeMs = media.OffsetMs;
            if (EndTimeMs > BeginTimeMs)
            {
                TimelineFraction = ComputeFraction(CurrentTimeMs, BeginTimeMs, EndTimeMs);
            }
        }
        else if (!IsDirectPlayback)
        {
            TimelineFraction = 1.0;
        }

        MediaId = Guid.NewGuid();
        var mediaId = MediaId;
        _pipeName = media.Name;
        _receivedBytes = 0;
        _lastSourceMs = EndTimeMs;
        _slowNoticeShown = false;
        LastDecodedMs = null;
        IsPaused = false;
        IsActiveMedia = false;
        IsAwaitingFirstFrame = true;
        CanPause = false;
        if (IsWelcomeVisible)
        {
            NoticeText = "正在缓冲画面…";
            NoticeIsError = false;
        }

        IsWelcomeVisible = false;
        NotifyStateChanged();

        _ = StartPlaybackForMediaAsync(sessionId, mediaId, media.Name);
    }

    private bool IsCurrentMedia(Guid sessionId, Guid mediaId) =>
        !_disposed && SessionId == sessionId && MediaId == mediaId;

    private async Task StartPlaybackForMediaAsync(Guid sessionId, Guid mediaId, string pipeName)
    {
        try
        {
            await _playback.SetSoundAsync(Volume, IsMuted, CancellationToken.None);
        }
        catch
        {
            // The first decoded frame triggers another sound update.
        }

        if (!IsCurrentMedia(sessionId, mediaId))
        {
            return;
        }

        bool ok;
        try
        {
            ok = await _playback.StartAsync(pipeName, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            ok = false;
        }

        Dispatch(() =>
        {
            if (!IsCurrentMedia(sessionId, mediaId))
            {
                return;
            }

            IsActiveMedia = ok;
            _mediaStartMonotonic = _lastProgress = _clock.MonotonicNow;
            _lastInput = TimeSpan.MinValue;
            if (!ok)
            {
                IsAwaitingFirstFrame = false;
                NoticeText = "播放引擎启动失败，请刷新。";
                NoticeIsError = true;
            }

            NotifyStateChanged();
        });
    }

    public async Task PollDecoderAsync(CancellationToken cancellationToken = default)
    {
        if (!IsActiveMedia || _disposed || Interlocked.Exchange(ref _pollInFlight, 1) != 0)
        {
            return;
        }

        var sessionId = SessionId;
        var mediaId = MediaId;
        PlaybackStats? stats;
        try
        {
            stats = await _playback.GetStatsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return;
        }
        finally
        {
            Volatile.Write(ref _pollInFlight, 0);
        }

        if (stats is null)
        {
            return;
        }

        var stat = stats.Value;
        Dispatch(() =>
        {
            if (!IsCurrentMedia(sessionId, mediaId))
            {
                return;
            }

            var now = _clock.MonotonicNow;
            var canRecover = FollowingLive && !IsPaused && !IsDraggingTimeline
                && !TimelineEnded && !IsBusy && now >= _statusHoldUntil && IsWorkerRunning;
            if (stat.ReceivedBytes > _receivedBytes || (!IsDirectPlayback && EndTimeMs > _lastSourceMs))
            {
                _lastInput = now;
            }
            _receivedBytes = stat.ReceivedBytes;
            _lastSourceMs = EndTimeMs;

            if (stat.HasError)
            {
                IsActiveMedia = false;
                CanPause = false;
                IsAwaitingFirstFrame = false;
                if (canRecover && !(IsDirectPlayback && stat.PipeClosed)
                    && stat.ReceivedBytes > 0 && _recoveries < 2)
                {
                    RecoverDecoder(replaceSource: true);
                    return;
                }
                SetNotice("当前流无法解码，请切换清晰度或刷新。", isError: true);
                return;
            }

            if (!canRecover)
            {
                _lastProgress = now;
            }
            if (!IsPaused && stat.TimeMs > 0 && LastDecodedMs != MediaOffsetMs + stat.TimeMs)
            {
                LastDecodedMs = MediaOffsetMs + stat.TimeMs;
                if (stat.Width > 0 && stat.Height > 0)
                {
                    _lastProgress = now;
                }
                if (!IsAwaitingFirstFrame && stat.TimeMs >= 30000 && (now - _mediaStartMonotonic).TotalSeconds >= 30)
                {
                    _recoveries = 0;
                }
            }

            // A silent network belongs to the bridge. Only repair a decoder with evidence of input.
            var inputAvailable = stat.BufferedBytes > 0 || _lastInput >= now - TimeSpan.FromSeconds(3);
            if (canRecover && inputAvailable
                && !(IsDirectPlayback && stat.PipeClosed)
                && (now - _lastProgress).TotalSeconds >= (stat.Ended ? 2 : IsAwaitingFirstFrame ? 18 : 12))
            {
                if (_recoveries < 2)
                {
                    RecoverDecoder(replaceSource: IsDirectPlayback || _recoveries > 0);
                }
                else if (!_slowNoticeShown)
                {
                    _slowNoticeShown = true;
                    SetNotice("画面仍未恢复，请刷新或切换清晰度。", isError: true);
                }
                return;
            }

            if (stat.Width > 0 && stat.Height > 0)
            {
                var sizeChanged = DecodedWidth != stat.Width || DecodedHeight != stat.Height;
                if (sizeChanged)
                {
                    DecodedWidth = stat.Width;
                    DecodedHeight = stat.Height;
                    UpdateQualityTooltip();
                }

                if (IsAwaitingFirstFrame)
                {
                    IsAwaitingFirstFrame = false;
                    CanPause = true;
                    NoticeText = string.Empty;
                    NoticeIsError = false;
                    _ = _playback.SetSoundAsync(Volume, IsMuted, CancellationToken.None);
                    NotifyStateChanged();
                }
                else if (sizeChanged)
                {
                    NotifyStateChanged();
                }
            }
            else if (
                IsAwaitingFirstFrame
                && !_slowNoticeShown
                && (_clock.MonotonicNow - _mediaStartMonotonic).TotalSeconds > SlowFrameThresholdSeconds
            )
            {
                _slowNoticeShown = true;
                SetNotice("画面加载较慢，可以切换清晰度或刷新。", isError: true);
            }
        });
    }

    private void RecoverDecoder(bool replaceSource)
    {
        _recoveries++;
        _lastProgress = _clock.MonotonicNow;
        var command = replaceSource ? BridgeCommand.RecoverMedia(_pipeName) : BridgeCommand.SeekToLive();
        SetNotice("正在恢复直播画面…");
        _ = SendCommandAsync(command, CancellationToken.None);
    }

    public async Task SetVolumeAsync(int volume, CancellationToken cancellationToken = default)
    {
        var clamped = Math.Clamp(volume, 0, 100);
        IsMuted = clamped == 0;
        if (!IsMuted)
        {
            RememberedVolume = clamped;
        }

        NotifyStateChanged();
        await _playback.SetSoundAsync(Volume, IsMuted, cancellationToken).ConfigureAwait(false);
    }

    public Task ToggleMuteAsync(CancellationToken cancellationToken = default) =>
        SetVolumeAsync(IsMuted ? RememberedVolume : 0, cancellationToken);

    public async Task TogglePauseAsync(CancellationToken cancellationToken = default)
    {
        if (!CanPause)
        {
            return;
        }

        IsPaused = !IsPaused;
        if (!IsDirectPlayback && IsPaused && FollowingLive)
        {
            CurrentTimeMs = Math.Clamp(LastDecodedMs ?? EndTimeMs, BeginTimeMs, Math.Max(BeginTimeMs, EndTimeMs));
            FollowingLive = false;
            TimelineFraction = ComputeFraction(CurrentTimeMs, BeginTimeMs, EndTimeMs);
        }

        PositionText = IsPaused ? "已暂停" : (IsDirectPlayback ? "直播中" : PlaybackPositionText());
        NotifyStateChanged();
        await _playback.SetPausedAsync(IsPaused, cancellationToken).ConfigureAwait(false);
    }

    public void BeginTimelineDrag()
    {
        if (!CanSeek || EndTimeMs <= BeginTimeMs)
        {
            return;
        }

        IsDraggingTimeline = true;
    }

    public void PreviewTimelineDrag(double fraction)
    {
        if (!CanSeek || EndTimeMs <= BeginTimeMs)
        {
            return;
        }

        IsDraggingTimeline = true;
        var (clamped, target, atLiveEdge) = ResolveTimelineTarget(fraction);
        TimelineFraction = clamped;
        PositionText = atLiveEdge
            ? (TimelineEnded ? "到末尾" : "直播中")
            : "−" + FormatDuration(EndTimeMs - target);

        NotifyStateChanged();
    }

    public async Task<bool> CommitTimelineDragAsync(double fraction, CancellationToken cancellationToken = default)
    {
        IsDraggingTimeline = false;
        if (!CanSeek || EndTimeMs <= BeginTimeMs || !IsWorkerRunning || IsDirectPlayback)
        {
            NotifyStateChanged();
            return false;
        }

        var (_, target, atLiveEdge) = ResolveTimelineTarget(fraction);
        await MoveToAsync(atLiveEdge ? -1L : target, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private (double Fraction, long Target, bool AtLiveEdge) ResolveTimelineTarget(double fraction)
    {
        var clamped = Math.Clamp(fraction, 0.0, 1.0);
        var target = BeginTimeMs + (long)Math.Round((EndTimeMs - BeginTimeMs) * clamped);
        return (clamped, target, clamped >= 0.997 || target >= EndTimeMs - 400);
    }

    public async Task<bool> ReturnToLiveAsync(CancellationToken cancellationToken = default)
    {
        if (!CanReturnToLive || !IsWorkerRunning || IsDirectPlayback)
        {
            return false;
        }

        IsDraggingTimeline = false;
        await MoveToAsync(-1L, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> StepSeekAsync(long deltaMs, CancellationToken cancellationToken = default)
    {
        if (!IsActiveMedia && !IsAwaitingFirstFrame)
        {
            return false;
        }

        if (!CanSeek || EndTimeMs <= BeginTimeMs || IsDirectPlayback)
        {
            SetNotice("当前视频暂不支持回看", isError: false);
            return false;
        }

        if (deltaMs > 0 && FollowingLive)
        {
            SetNotice("已在最新直播", isError: false);
            return false;
        }

        var baseMs = FollowingLive ? EndTimeMs : CurrentTimeMs;
        if (deltaMs < 0 && baseMs <= BeginTimeMs + 400)
        {
            SetNotice("已在最早可回看位置", isError: false);
            return false;
        }

        var seconds = Math.Abs(deltaMs) / 1000;
        var target = deltaMs < 0 ? Math.Max(BeginTimeMs, baseMs + deltaMs) : baseMs + deltaMs;
        var returnToLive = deltaMs >= 0 && target >= EndTimeMs - 1500;
        var sessionId = SessionId;
        await MoveToAsync(returnToLive ? -1L : target, cancellationToken);
        if (SessionId == sessionId)
        {
            var direction = deltaMs < 0 ? "快退" : "快进";
            SetNotice(returnToLive
                ? "已回到最新直播"
                : $"{direction} {seconds} 秒  −{FormatDuration(EndTimeMs - target)}");
        }

        return true;
    }

    private string PlaybackPositionText()
    {
        var lag = EndTimeMs - CurrentTimeMs;
        return !FollowingLive && lag > 0
            ? "−" + FormatDuration(lag)
            : (TimelineEnded ? "已结束" : "直播中");
    }

    private async Task MoveToAsync(long targetMs, CancellationToken cancellationToken)
    {
        FollowingLive = targetMs < 0;
        IsReplayMode = targetMs >= 0;
        CurrentTimeMs = FollowingLive
            ? EndTimeMs
            : Math.Clamp(targetMs, BeginTimeMs, Math.Max(BeginTimeMs, EndTimeMs));
        LastDecodedMs = null;
        _statusHoldUntil = _clock.MonotonicNow + TimeSpan.FromSeconds(SeekHoldSeconds);
        TimelineFraction = FollowingLive ? 1.0 : ComputeFraction(CurrentTimeMs, BeginTimeMs, EndTimeMs);

        PositionText = PlaybackPositionText();

        NotifyStateChanged();
        await SendCommandAsync(
            FollowingLive ? BridgeCommand.SeekToLive() : BridgeCommand.Seek(CurrentTimeMs),
            cancellationToken
        ).ConfigureAwait(false);
    }

    private void HandleTimelineEvent(BridgeEvent ev)
    {
        if (IsDraggingTimeline || !ev.TryParseTimeline(out var timeline) || timeline is null)
        {
            return;
        }

        IsDirectPlayback = false;
        BeginTimeMs = timeline.FirstMs;
        EndTimeMs = timeline.LastMs;
        TimelineEnded = timeline.Ended;
        HistoryText = "可回看 " + FormatDuration(timeline.LastMs - timeline.FirstMs);

        if (_clock.MonotonicNow < _statusHoldUntil)
        {
            (TimelineChanged ?? StateChanged)?.Invoke();
            return;
        }

        if (FollowingLive && !IsPaused && !TimelineEnded)
        {
            CurrentTimeMs = timeline.LastMs;
            TimelineFraction = 1.0;
        }
        else
        {
            var decoded = LastDecodedMs ?? (IsAwaitingFirstFrame ? CurrentTimeMs : timeline.CurrentMs);
            var cursor = IsPaused ? CurrentTimeMs : Math.Max(CurrentTimeMs, decoded);
            CurrentTimeMs = Math.Clamp(cursor, timeline.FirstMs, timeline.LastMs);
            TimelineFraction = ComputeFraction(CurrentTimeMs, timeline.FirstMs, timeline.LastMs);
        }

        CanSeek = timeline.LastMs - timeline.FirstMs >= 1000;
        CanReturnToLive = timeline.LastMs > timeline.FirstMs;
        LiveButtonText = TimelineEnded ? "到末尾" : "回到直播";

        var lag = timeline.LastMs - CurrentTimeMs;
        PositionText = timeline.State == "closed" ? "已中断" : (IsPaused ? "已暂停" : PlaybackPositionText());

        if (string.Equals(timeline.State, "end", StringComparison.Ordinal) && TimelineEnded && lag < 1800)
        {
            CanPause = false;
        }

        (TimelineChanged ?? StateChanged)?.Invoke();
    }

    private static double ComputeFraction(long currentMs, long beginMs, long endMs)
    {
        var span = Math.Max(1L, endMs - beginMs);
        return Math.Clamp((currentMs - beginMs) / (double)span, 0.0, 1.0);
    }

    private static string FormatDuration(long ms)
    {
        var sec = Math.Max(ms, 0) / 1000;
        return $"{sec / 60:00}:{sec % 60:00}";
    }
}
