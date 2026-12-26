namespace Livenook.Core.Danmaku;

public sealed class DanmakuBulletState
{
    public required long Id { get; init; }

    public required string Text { get; init; }

    public required int Track { get; init; }

    public double X { get; set; }

    public double Y { get; set; }

    public double Width { get; set; }

    public double Height { get; set; }

    public double SpeedPxPerSec { get; set; }

    public double RightX => X + Width;
}

public sealed record DanmakuStepResult(
    DanmakuBulletState? Spawned,
    IReadOnlyList<long> RemovedIds,
    bool HasWork
);

public sealed record DanmakuRelayoutResult(
    IReadOnlyList<long> RemovedIds,
    bool FontChanged
);

/// <summary>
/// Pure C# scrolling danmaku scheduler matching Danmaku.swift physics, dual-constraint track collision,
/// 3 s dedup + keyword filter, 36-item paced queue, and live config updates.
/// </summary>
public sealed class DanmakuScheduler
{
    public const double TopInset = 10.0;
    public const int MaxBulletTextLength = 80;

    private readonly DanmakuFilter _filter = new();
    private readonly DanmakuQueue _queue = new();
    private readonly List<DanmakuBulletState> _active = [];
    private long _nextBulletId;

    public DanmakuScheduler(DanmakuConfig? initialConfig = null)
    {
        Config = (initialConfig ?? DanmakuConfig.Defaults).Clamped();
        _filter.Configure(Config.DedupSpam, Config.BlockedKeywords);
    }

    public DanmakuConfig Config { get; private set; }

    public double ViewportWidth { get; private set; }

    public double ViewportHeight { get; private set; }

    public bool IsPaused { get; private set; }

    public bool IsReplayHidden { get; private set; }

    public IReadOnlyList<DanmakuBulletState> ActiveBullets => _active;

    public int QueuedCount => _queue.Count;

    public bool IsVisibleAndRunning =>
        Config.Enabled && !IsReplayHidden && !IsPaused && ViewportWidth > 40 && ViewportHeight > 40;

    public bool HasWork => IsVisibleAndRunning && (_active.Count > 0 || !_queue.IsEmpty);

    public double TrackHeight => Math.Ceiling(Config.FontSize * 1.42);

    public int TrackCount
    {
        get
        {
            var usable = Math.Max(0.0, ViewportHeight * Config.Area.ToRatio() - TopInset);
            return Math.Max(1, (int)Math.Floor(usable / TrackHeight));
        }
    }

    public double ComputeBulletSpeed(double bulletWidth) =>
        (Math.Max(120.0, ViewportWidth) + bulletWidth) / Config.Speed.ToDurationSeconds();

    public double ComputeTrackY(int track, double bulletHeight)
    {
        var trackH = TrackHeight;
        return TopInset + track * trackH + Math.Max(0.0, (trackH - bulletHeight) * 0.5);
    }

    public IReadOnlyList<long> SetViewportSize(double width, double height)
    {
        ViewportWidth = Math.Max(0.0, width);
        ViewportHeight = Math.Max(0.0, height);
        return RelayoutActive(rerender: false, measureText: null);
    }

    public DanmakuRelayoutResult ApplyConfig(
        DanmakuConfig next,
        Func<string, double, (double Width, double Height)>? measureText = null
    )
    {
        var clamped = next.Clamped();
        var fontChanged = Math.Abs(Config.FontSize - clamped.FontSize) > 0.0001;
        var speedChanged = Config.Speed != clamped.Speed;
        var areaChanged = Config.Area != clamped.Area;

        Config = clamped;
        _filter.Configure(Config.DedupSpam, Config.BlockedKeywords);

        if (!Config.Enabled)
        {
            var removed = Clear();
            return new DanmakuRelayoutResult(removed, fontChanged);
        }

        if (_active.Count == 0)
        {
            return new DanmakuRelayoutResult(Array.Empty<long>(), fontChanged);
        }

        if (fontChanged || areaChanged)
        {
            var removed = RelayoutActive(fontChanged, measureText);
            return new DanmakuRelayoutResult(removed, fontChanged);
        }

        if (speedChanged)
        {
            foreach (var bullet in _active)
            {
                bullet.SpeedPxPerSec = ComputeBulletSpeed(bullet.Width);
            }
        }

        return new DanmakuRelayoutResult(Array.Empty<long>(), FontChanged: false);
    }

    public void SetPaused(bool paused)
    {
        IsPaused = paused;
    }

    public IReadOnlyList<long> SetReplayHidden(bool hidden)
    {
        if (IsReplayHidden == hidden)
        {
            return Array.Empty<long>();
        }

        IsReplayHidden = hidden;
        return hidden ? Clear() : Array.Empty<long>();
    }

    public IReadOnlyList<long> Clear(bool resetFilter = false)
    {
        _queue.Clear();
        if (resetFilter)
        {
            _filter.Reset();
        }

        if (_active.Count == 0)
        {
            return Array.Empty<long>();
        }

        var removed = _active.Select(b => b.Id).ToList();
        _active.Clear();
        return removed;
    }

    public DanmakuBulletState? Enqueue(
        IReadOnlyList<string> rawTexts,
        double nowSeconds,
        Func<string, double, (double Width, double Height)> measureText
    )
    {
        if (!IsVisibleAndRunning || rawTexts.Count == 0)
        {
            return null;
        }

        var accepted = new List<string>(rawTexts.Count);
        foreach (var raw in rawTexts)
        {
            if (!_filter.Accepts(raw, nowSeconds))
            {
                continue;
            }

            var collapsed = CollapseWhitespace(raw);
            if (string.IsNullOrEmpty(collapsed))
            {
                continue;
            }

            accepted.Add(collapsed.Length <= MaxBulletTextLength ? collapsed : collapsed[..MaxBulletTextLength]);
        }

        if (accepted.Count == 0)
        {
            return null;
        }

        _queue.Append(accepted, nowSeconds);
        var ready = _queue.PopReady(nowSeconds);
        return ready is null ? null : TrySpawn(ready, measureText);
    }

    public DanmakuStepResult Step(
        double dtSeconds,
        double nowSeconds,
        Func<string, double, (double Width, double Height)> measureText
    )
    {
        if (!IsVisibleAndRunning)
        {
            return new DanmakuStepResult(null, Array.Empty<long>(), HasWork: false);
        }

        var dt = Math.Clamp(dtSeconds, 0.0, 0.05);
        List<long>? removed = null;

        if (_active.Count > 0 && dt > 0)
        {
            for (var i = _active.Count - 1; i >= 0; i--)
            {
                var bullet = _active[i];
                bullet.X -= bullet.SpeedPxPerSec * dt;
                if (bullet.RightX <= -12.0)
                {
                    removed ??= [];
                    removed.Add(bullet.Id);
                    _active.RemoveAt(i);
                }
            }
        }

        DanmakuBulletState? spawned = null;
        if (!_queue.IsEmpty)
        {
            var ready = _queue.PopReady(nowSeconds);
            if (ready is not null)
            {
                spawned = TrySpawn(ready, measureText);
            }
        }

        return new DanmakuStepResult(
            spawned,
            removed ?? (IReadOnlyList<long>)Array.Empty<long>(),
            HasWork
        );
    }

    public int? FindAvailableTrack(double bulletWidth, double speedPxPerSec)
    {
        var tracks = TrackCount;
        var maxBullets = Config.Density.MaxActive(tracks);
        if (_active.Count >= maxBullets)
        {
            return null;
        }

        var viewWidth = ViewportWidth;
        var minGap = Config.Density.ToMinGap();

        var rightmost = new DanmakuBulletState?[tracks];
        foreach (var bullet in _active)
        {
            if (bullet.Track >= tracks)
            {
                continue;
            }

            var existing = rightmost[bullet.Track];
            if (existing is null || bullet.RightX > existing.RightX)
            {
                rightmost[bullet.Track] = bullet;
            }
        }

        for (var track = 0; track < tracks; track++)
        {
            var prev = rightmost[track];
            if (prev is null)
            {
                return track;
            }

            // Constraint 1: previous bullet must fully clear the right edge + minimum gap.
            if (prev.RightX > viewWidth - minGap)
            {
                continue;
            }

            // Constraint 2: faster new bullet must not catch up to previous bullet before left exit.
            if (speedPxPerSec > prev.SpeedPxPerSec)
            {
                var prevExitTime = Math.Max(0.0, prev.RightX) / prev.SpeedPxPerSec;
                var newArriveLeftTime = Math.Max(0.0, viewWidth - minGap) / speedPxPerSec;
                if (prevExitTime > newArriveLeftTime)
                {
                    continue;
                }
            }

            return track;
        }

        return null;
    }

    private DanmakuBulletState? TrySpawn(
        string text,
        Func<string, double, (double Width, double Height)> measureText
    )
    {
        if (!IsVisibleAndRunning)
        {
            return null;
        }

        var (width, height) = measureText(text, Config.FontSize);
        if (width <= 0 || height <= 0)
        {
            return null;
        }

        var speed = ComputeBulletSpeed(width);
        var track = FindAvailableTrack(width, speed);
        if (!track.HasValue)
        {
            return null;
        }

        var bullet = new DanmakuBulletState
        {
            Id = ++_nextBulletId,
            Text = text,
            Track = track.Value,
            X = ViewportWidth,
            Y = ComputeTrackY(track.Value, height),
            Width = width,
            Height = height,
            SpeedPxPerSec = speed,
        };
        _active.Add(bullet);
        return bullet;
    }

    private IReadOnlyList<long> RelayoutActive(
        bool rerender,
        Func<string, double, (double Width, double Height)>? measureText
    )
    {
        if (_active.Count == 0)
        {
            return Array.Empty<long>();
        }

        var maxTracks = TrackCount;
        List<long>? removed = null;

        for (var i = _active.Count - 1; i >= 0; i--)
        {
            var bullet = _active[i];
            if (bullet.Track >= maxTracks)
            {
                removed ??= [];
                removed.Add(bullet.Id);
                _active.RemoveAt(i);
                continue;
            }

            if (rerender && measureText is not null)
            {
                var (w, h) = measureText(bullet.Text, Config.FontSize);
                if (w > 0 && h > 0)
                {
                    bullet.Width = w;
                    bullet.Height = h;
                }
            }

            bullet.SpeedPxPerSec = ComputeBulletSpeed(bullet.Width);
            bullet.Y = ComputeTrackY(bullet.Track, bullet.Height);
        }

        return removed ?? (IReadOnlyList<long>)Array.Empty<long>();
    }

    private static string CollapseWhitespace(string raw)
    {
        var parts = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', parts);
    }
}
