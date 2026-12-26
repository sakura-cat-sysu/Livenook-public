using Livenook.Core.Abstractions;
using Livenook.Core.Session;
using Xunit;

namespace Livenook.Tests;

public sealed class TimeshiftTests
{
    private static async Task<(RoomSessionController Session, FakeClock Clock, FakePlayback Playback, FakeRoomWorker Worker)>
        StartPlayingFlvAsync()
    {
        var clock = new FakeClock(monotonicNow: TimeSpan.FromSeconds(200));
        var playback = new FakePlayback();
        var worker = new FakeRoomWorker();
        var session = new RoomSessionController(
            workerFactory: () => worker,
            playback: playback,
            clock: clock,
            createSessionDirectory: () => "fake-ts-dir",
            deleteSessionDirectory: _ => { }
        );

        session.UpdateInputText("https://live.bilibili.com/21452505");
        Assert.True(await session.SubmitInputAsync());

        worker.Emit("media", ("name", "0123456789abcdef01234567"), ("offset", "0"), ("archive", "0"));
        playback.NextStats = new PlaybackStats(1280, 720, HasError: false, TimeMs: 1000);
        await session.PollDecoderAsync();

        // 60 seconds of buffered FLV history [0, 60000].
        worker.Emit("time", ("first", "0"), ("last", "60000"), ("current", "60000"), ("state", "play"), ("ended", "0"));
        return (session, clock, playback, worker);
    }

    [Fact]
    public async Task FlvPause_DelaysTheClockWithoutEnteringReplay()
    {
        var (session, _, playback, worker) = await StartPlayingFlvAsync();
        await session.TogglePauseAsync();
        Assert.True(session.IsPaused);
        Assert.False(session.FollowingLive);
        Assert.False(session.IsReplayMode);
        var frozen = session.CurrentTimeMs;
        worker.Emit("time", ("first", "0"), ("last", "62000"), ("current", "62000"), ("state", "play"), ("ended", "0"));
        Assert.Equal(frozen, session.CurrentTimeMs);

        await session.TogglePauseAsync();
        Assert.False(session.IsPaused);
        Assert.False(session.FollowingLive);
        Assert.False(session.IsReplayMode);
        Assert.Empty(worker.SentCommands);

        Assert.True(await session.CommitTimelineDragAsync(0.5));
        Assert.True(session.IsReplayMode);
        worker.Emit("media", ("name", "fedcba9876543210fedcba98"), ("offset", "31000"), ("archive", "1"));
        playback.NextStats = new PlaybackStats(1280, 720, HasError: false, TimeMs: 500);
        await session.PollDecoderAsync();
        await session.TogglePauseAsync();
        Assert.True(session.IsPaused);
        Assert.True(session.IsReplayMode);
        await session.TogglePauseAsync();
        Assert.True(session.IsReplayMode);
        Assert.True(await session.ReturnToLiveAsync());
        Assert.True(session.FollowingLive);
        Assert.False(session.IsReplayMode);
        Assert.Equal("-1", worker.SentCommands.Last().Value);
    }

    [Fact]
    public async Task TimelineDrag_PreviewsWithoutSeeking_AndCommitsOnceOnRelease()
    {
        var (session, _, _, worker) = await StartPlayingFlvAsync();

        Assert.True(session.CanSeek);
        Assert.True(session.CanReturnToLive);
        Assert.Equal("可回看 01:00", session.HistoryText);
        Assert.Equal(1.0, session.TimelineFraction, 3);
        Assert.Equal("直播中", session.PositionText);

        // Drag to midpoint: sends zero seek commands and ignores incoming time ticks during drag.
        session.BeginTimelineDrag();
        session.PreviewTimelineDrag(0.5);
        Assert.Equal("−00:30", session.PositionText);
        Assert.Empty(worker.SentCommands);

        worker.Emit("time", ("first", "0"), ("last", "65000"), ("current", "65000"), ("state", "play"), ("ended", "0"));
        Assert.Equal(0.5, session.TimelineFraction, 3);

        // Release drag -> single seek command at 30000ms.
        Assert.True(await session.CommitTimelineDragAsync(0.5));
        Assert.False(session.IsDraggingTimeline);
        Assert.False(session.FollowingLive);
        Assert.True(session.IsReplayMode);
        Assert.True(session.IsLiveButtonHighlighted);
        Assert.Single(worker.SentCommands);
        Assert.Equal("seek", worker.SentCommands[0].Op);
        Assert.Equal("30000", worker.SentCommands[0].Value);

        // Dragging near live edge (>= 0.997 or within 400ms of end) snaps to live (-1).
        Assert.True(await session.CommitTimelineDragAsync(0.998));
        Assert.Equal(2, worker.SentCommands.Count);
        Assert.Equal("-1", worker.SentCommands[1].Value);
        Assert.True(session.FollowingLive);
    }

    [Fact]
    public async Task SeekCooldownHold_PreventsThumbSnapbackUntilCooldownExpires()
    {
        var (session, clock, playback, worker) = await StartPlayingFlvAsync();

        Assert.True(await session.CommitTimelineDragAsync(0.25)); // target = 15000ms
        Assert.Equal(15000, session.CurrentTimeMs);

        // Stale time tick within 1.2s cooldown must NOT snap CurrentTimeMs/Fraction back to 60000!
        clock.AdvanceSeconds(0.5);
        worker.Emit("time", ("first", "0"), ("last", "62000"), ("current", "60000"), ("state", "play"), ("ended", "0"));
        Assert.Equal(15000, session.CurrentTimeMs);
        Assert.Equal("可回看 01:02", session.HistoryText);

        // New archive media segment starts at offset 15000, decoder advances 2500ms after cooldown expires.
        worker.Emit("media", ("name", "fedcba9876543210fedcba98"), ("offset", "15000"), ("archive", "1"));
        playback.NextStats = new PlaybackStats(1280, 720, HasError: false, TimeMs: 2500);
        await session.PollDecoderAsync();

        clock.AdvanceSeconds(1.0); // total 1.5s > 1.2s
        worker.Emit("time", ("first", "0"), ("last", "64000"), ("current", "17000"), ("state", "play"), ("ended", "0"));
        Assert.Equal(17500, session.CurrentTimeMs); // offset(15000) + decoded(2500)
        Assert.Equal("−00:46", session.PositionText);
    }

    [Fact]
    public async Task StepSeek_HandlesBackwardForwardBoundariesAndRawRejection()
    {
        var (session, clock, _, worker) = await StartPlayingFlvAsync();

        // Already at live -> +10s notifies without seeking.
        Assert.False(await session.StepSeekAsync(10_000));
        Assert.Equal("已在最新直播", session.NoticeText);
        Assert.Empty(worker.SentCommands);

        // -10s from 60000 -> seeks to 50000.
        Assert.True(await session.StepSeekAsync(-10_000));
        Assert.Single(worker.SentCommands);
        Assert.Equal("50000", worker.SentCommands[0].Value);
        Assert.Contains("快退 10 秒", session.NoticeText);

        // +10s from 50000 (>= 60000 - 1500) -> snaps back to live (-1).
        Assert.True(await session.StepSeekAsync(10_000));
        Assert.Equal(2, worker.SentCommands.Count);
        Assert.Equal("-1", worker.SentCommands[1].Value);
        Assert.Equal("已回到最新直播", session.NoticeText);

        // Seek all the way to earliest boundary, then -10s again -> notifies earliest.
        Assert.True(await session.CommitTimelineDragAsync(0.0));
        clock.AdvanceSeconds(2.0);
        Assert.False(await session.StepSeekAsync(-10_000));
        Assert.Equal("已在最早可回看位置", session.NoticeText);

        // Switching to non-FLV raw disables seek and shows unsupported notice.
        worker.Emit("raw");
        Assert.True(session.IsDirectPlayback);
        Assert.False(session.CanSeek);
        Assert.False(session.CanReturnToLive);
        Assert.Equal("该格式不支持回看", session.HistoryText);
        Assert.False(await session.StepSeekAsync(-10_000));
        Assert.Equal("当前视频暂不支持回看", session.NoticeText);
    }

    [Fact]
    public async Task OfflineEndedAndClosedStates_AllowCachedScrubAndDisablePauseAtEnd()
    {
        var (session, clock, playback, worker) = await StartPlayingFlvAsync();

        // Streamer goes offline: ended="1" while still watching earlier cached content.
        worker.Emit("status", ("text", "主播已下播，仍可拖动回看已缓存内容。"));
        worker.Emit("time", ("first", "0"), ("last", "60000"), ("current", "60000"), ("state", "play"), ("ended", "1"));
        Assert.True(session.TimelineEnded);
        Assert.Equal("到末尾", session.LiveButtonText);
        Assert.Equal("已结束", session.PositionText);
        Assert.True(session.IsLiveButtonHighlighted);
        Assert.True(session.CanSeek);

        // Reaching exact end (state="end" && ended && lag < 1800) disables pause.
        worker.Emit("time", ("first", "0"), ("last", "60000"), ("current", "59500"), ("state", "end"), ("ended", "1"));
        Assert.False(session.CanPause);

        // Dragging back into cached archive still works and re-enables pause after first frame!
        Assert.True(await session.CommitTimelineDragAsync(0.5));
        worker.Emit("media", ("name", "aaaaaaaaaaaaaaaaaaaaaaaa"), ("offset", "30000"), ("archive", "1"));
        playback.NextStats = new PlaybackStats(1280, 720, HasError: false, TimeMs: 500);
        await session.PollDecoderAsync();
        Assert.True(session.CanPause);

        // state="closed" reports "已中断".
        clock.AdvanceSeconds(2.0);
        worker.Emit("time", ("first", "0"), ("last", "60000"), ("current", "30500"), ("state", "closed"), ("ended", "1"));
        Assert.Equal("已中断", session.PositionText);
    }

    [Fact]
    public async Task ReturnToLive_AndAutoReconnectStatus_WorkCleanly()
    {
        var (session, clock, _, worker) = await StartPlayingFlvAsync();

        Assert.True(await session.StepSeekAsync(-10_000));
        Assert.False(session.FollowingLive);

        Assert.True(await session.ReturnToLiveAsync());
        Assert.True(session.FollowingLive);
        Assert.Equal("-1", worker.SentCommands[^1].Value);

        // Seamless auto-reconnect continues timeline smoothly.
        worker.Emit("status", ("text", "直播连接已自动恢复"));
        Assert.Equal("直播连接已自动恢复", session.NoticeText);
        Assert.False(session.NoticeIsError);

        clock.AdvanceSeconds(2.0);
        worker.Emit("time", ("first", "0"), ("last", "75000"), ("current", "75000"), ("state", "play"), ("ended", "0"));
        Assert.Equal("直播中", session.PositionText);
        Assert.Equal("可回看 01:15", session.HistoryText);
    }

    [Fact]
    public void CleanupStaleSessionDirectories_DeletesUnlockedAndSkipsLockedOrUnrelated()
    {
        var sandboxRoot = Path.Combine(Path.GetTempPath(), "livenook-test-cleanup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sandboxRoot);
        try
        {
            var staleDir = Path.Combine(sandboxRoot, RoomSessionController.SessionDirectoryPrefix + "stale");
            var activeDir = Path.Combine(sandboxRoot, RoomSessionController.SessionDirectoryPrefix + "active");
            var otherDir = Path.Combine(sandboxRoot, "unrelated-folder");
            Directory.CreateDirectory(staleDir);
            Directory.CreateDirectory(activeDir);
            Directory.CreateDirectory(otherDir);

            File.WriteAllText(Path.Combine(staleDir, "cache.bin"), "old");
            var lockedPath = Path.Combine(activeDir, "cache.bin");
            using (var lockStream = new FileStream(lockedPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                var removed = RoomSessionController.CleanupStaleSessionDirectories(sandboxRoot);
                Assert.Equal(1, removed);
                Assert.False(Directory.Exists(staleDir));
                Assert.True(Directory.Exists(activeDir));
                Assert.True(Directory.Exists(otherDir));
            }
        }
        finally
        {
            try
            {
                Directory.Delete(sandboxRoot, recursive: true);
            }
            catch
            {
            }
        }
    }
}
