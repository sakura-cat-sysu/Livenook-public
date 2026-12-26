using Livenook.Core.Chat;
using Livenook.Core.Danmaku;
using Xunit;

namespace Livenook.Tests;

public sealed class ChatAndDanmakuTests
{
    private static (double Width, double Height) FixedMeasure(string text, double fontSize) =>
        (Math.Max(20.0, text.Length * fontSize * 0.6), Math.Ceiling(fontSize * 1.25));

    [Fact]
    public void ChatBuffer_Retains500WhenPinned_ExpandsTo1500WhenScrolledUp_AndTrimsOnReturn()
    {
        var buffer = new ChatBuffer();

        // Batch 600 messages while pinned to bottom -> trims to 500, unread stays 0.
        for (var i = 1; i <= 600; i++)
        {
            buffer.Enqueue($"user{i}", $"msg-{i}");
        }

        var firstFlush = buffer.Flush(isPinnedAtBottom: true, hasTextSelection: false);
        Assert.Equal(500, buffer.Entries.Count);
        Assert.Equal(100, firstFlush.TrimmedFromFront);
        Assert.True(firstFlush.ShouldScrollToBottom);
        Assert.Equal(0, firstFlush.UnreadCount);
        Assert.False(firstFlush.ShowUnreadPill);
        Assert.Equal("msg-101", buffer.Entries[0].Text);
        Assert.Equal(600, firstFlush.DanmakuTexts.Count);

        // User scrolls up -> reading buffer holds up to 1500 without trimming at 500.
        Assert.Equal(0, buffer.OnUserScrolled(isPinnedAtBottom: false, viewportSizeChanged: false, sidebarHidden: false));
        Assert.False(buffer.FollowsBottom);

        for (var i = 601; i <= 1700; i++)
        {
            buffer.Enqueue($"user{i}", $"msg-{i}");
        }

        var secondFlush = buffer.Flush(isPinnedAtBottom: false, hasTextSelection: false);
        Assert.Equal(1500, buffer.Entries.Count);
        Assert.Equal(100, secondFlush.TrimmedFromFront); // 500 + 1100 - 1500 = 100
        Assert.False(secondFlush.ShouldScrollToBottom);
        Assert.Equal(1100, secondFlush.UnreadCount);
        Assert.True(secondFlush.ShowUnreadPill);

        // Jumping back to latest trims smoothly back down to 500 and clears unread.
        var trimmedOnReturn = buffer.JumpToLatest();
        Assert.Equal(1000, trimmedOnReturn);
        Assert.Equal(500, buffer.Entries.Count);
        Assert.True(buffer.FollowsBottom);
        Assert.Equal(0, buffer.UnreadCount);
        Assert.False(buffer.ShowUnreadPill);
    }

    [Fact]
    public void ChatBuffer_FullscreenResizeDoesNotStopFollowingNewMessages()
    {
        var buffer = new ChatBuffer();
        buffer.Enqueue("观众", "全屏前");
        buffer.Flush(true, false);
        buffer.OnUserScrolled(isPinnedAtBottom: false, viewportSizeChanged: false, sidebarHidden: true);
        buffer.Enqueue("观众", "全屏中");
        Assert.True(buffer.Flush(false, false).ShouldScrollToBottom);
        buffer.OnUserScrolled(isPinnedAtBottom: false, viewportSizeChanged: true, sidebarHidden: false);
        buffer.Enqueue("观众", "退出全屏后");
        var result = buffer.Flush(false, false);
        Assert.True(result.ShouldScrollToBottom);
        Assert.Equal(0, result.UnreadCount);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ChatBuffer_LayoutCannotAcknowledgeUnreadMessages(bool resized, bool hidden)
    {
        var buffer = new ChatBuffer();
        buffer.Enqueue("观众", "第一条");
        buffer.Flush(true, false);
        buffer.OnUserScrolled(false, false, false);
        buffer.Enqueue("观众", "第二条");
        buffer.Flush(false, false);
        Assert.Equal(0, buffer.OnUserScrolled(true, resized, hidden));
        Assert.False(buffer.FollowsBottom);
        Assert.Equal(1, buffer.UnreadCount);
        Assert.True(buffer.ShowUnreadPill);
        buffer.OnUserScrolled(true, false, false);
        Assert.True(buffer.FollowsBottom);
        Assert.Equal(0, buffer.UnreadCount);
    }

    [Fact]
    public void ChatBuffer_PreservesReadingModeDuringTextSelection_AndClipsLongFields()
    {
        var buffer = new ChatBuffer();
        buffer.Enqueue("", "   hello world   ");
        var r1 = buffer.Flush(isPinnedAtBottom: true, hasTextSelection: false);
        Assert.Single(r1.Added);
        Assert.Equal("观众", r1.Added[0].Sender);
        Assert.Equal("hello world", r1.Added[0].Text);

        // Even if pinned at bottom, active text selection prevents auto-scroll jump!
        buffer.Enqueue(new string('A', 100), new string('B', 900));
        var r2 = buffer.Flush(isPinnedAtBottom: true, hasTextSelection: true);
        Assert.False(r2.ShouldScrollToBottom);
        Assert.Equal(1, r2.UnreadCount);
        Assert.Equal(ChatBuffer.MaxSenderLength, r2.Added[0].Sender.Length);
        Assert.Equal(ChatBuffer.MaxTextLength, r2.Added[0].Text.Length);
    }

    [Fact]
    public void DanmakuFilter_Enforces3SecondDedupAndCaseInsensitiveKeywordBlock()
    {
        var filter = new DanmakuFilter();
        filter.Configure(dedup: true, keywords: ["剧透", "AdLink"]);

        Assert.False(filter.Accepts("千万别剧透啊", 10.0));
        Assert.False(filter.Accepts("visit adlink.com", 10.0));
        Assert.True(filter.Accepts("666666", 10.0));
        Assert.False(filter.Accepts("666666", 12.5)); // within 3s window
        Assert.True(filter.Accepts("666666", 13.1));  // after 3s window

        filter.Configure(dedup: false, keywords: []);
        Assert.True(filter.Accepts("666666", 13.2));
        Assert.True(filter.Accepts("666666", 13.3));
    }

    [Fact]
    public void DanmakuQueue_Enforces36CapacityAnd1_5SecondExpiry()
    {
        var queue = new DanmakuQueue();
        var burst = Enumerable.Range(1, 50).Select(i => $"m{i}").ToList();
        queue.Append(burst, nowSeconds: 10.0);

        Assert.Equal(36, queue.Count);
        Assert.Equal("m15", queue.PopReady(10.0)); // kept latest 36 (m15..m50)

        // Advance past 1.5s max wait -> remaining stale items expire cleanly.
        Assert.Null(queue.PopReady(11.6));
        Assert.True(queue.IsEmpty);
    }

    [Fact]
    public void DanmakuQueue_CombinesBurstsAndResetsPacingOnClear()
    {
        var queue = new DanmakuQueue();
        queue.Append(["old", "boundary"], 1.0);
        queue.Append(Enumerable.Range(1, 35).Select(i => $"m{i}").ToArray(), 2.0);

        Assert.Equal(36, queue.Count);
        Assert.Equal("boundary", queue.PopReady(2.5));
        Assert.Null(queue.PopReady(2.5));
        Assert.Equal("m1", queue.PopReady(2.8));

        queue.Clear();
        queue.Append(["new"], 2.8);
        Assert.Equal("new", queue.PopReady(2.8));
        Assert.True(queue.IsEmpty);
    }

    [Fact]
    public void DanmakuScheduler_DualConstraintCollision_SpeedUpdate_AndPauseReplaySemantics()
    {
        var cfg = DanmakuConfig.Defaults with
        {
            Area = DanmakuArea.Half,
            Speed = DanmakuSpeed.Normal, // 8.0s
            Density = DanmakuDensity.Medium,
            DedupSpam = false,
        };
        var scheduler = new DanmakuScheduler(cfg);
        scheduler.SetViewportSize(1000, 600);

        // Spawn first short bullet on track 0.
        var b1 = scheduler.Enqueue(["短弹幕"], nowSeconds: 1.0, FixedMeasure);
        Assert.NotNull(b1);
        Assert.Equal(0, b1!.Track);

        // Immediately after (b1 hasn't cleared right edge + gap), next bullet must go to track 1!
        var b2 = scheduler.Enqueue(["一条非常非常长的滚动弹幕内容测试追尾约束"], nowSeconds: 1.5, FixedMeasure);
        Assert.NotNull(b2);
        Assert.Equal(1, b2!.Track);

        // Dual constraint check: move b1 just past right edge + gap, then test if a much faster longer bullet
        // would overtake b1 before b1 exits left edge -> track 0 must be rejected in favor of a free track!
        b1.X = 1000 - b1.Width - 30; // clears gap (26px), rightX = 970
        var fastLongWidth = 600.0;
        var fastLongSpeed = scheduler.ComputeBulletSpeed(fastLongWidth); // faster than short b1!
        Assert.True(fastLongSpeed > b1.SpeedPxPerSec);
        var chosenTrack = scheduler.FindAvailableTrack(fastLongWidth, fastLongSpeed);
        Assert.NotNull(chosenTrack);
        Assert.NotEqual(0, chosenTrack!.Value);

        // Live speed change (Normal 8s -> Fast 5.5s) immediately speeds up active bullets!
        var oldSpeed = b1.SpeedPxPerSec;
        scheduler.ApplyConfig(cfg with { Speed = DanmakuSpeed.Fast }, FixedMeasure);
        Assert.True(b1.SpeedPxPerSec > oldSpeed);
        Assert.Equal(scheduler.ComputeBulletSpeed(b1.Width), b1.SpeedPxPerSec, 3);

        // Pause freezes bullets without clearing.
        scheduler.SetPaused(true);
        var frozenX = b1.X;
        var pausedStep = scheduler.Step(0.05, 2.0, FixedMeasure);
        Assert.False(pausedStep.HasWork);
        Assert.Equal(frozenX, b1.X);
        Assert.Equal(2, scheduler.ActiveBullets.Count);

        // Replay mode hides & clears all active bullets.
        scheduler.SetPaused(false);
        var cleared = scheduler.SetReplayHidden(true);
        Assert.Equal(2, cleared.Count);
        Assert.Empty(scheduler.ActiveBullets);
    }

    [Fact]
    public void DanmakuConfigStore_PersistsAtomicallyClampsValuesAndHandlesCorruptFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "livenook-danmaku-test-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, DanmakuConfigStore.FileName);
        try
        {
            var store = new DanmakuConfigStore(path);
            var changed = store.Update(new DanmakuConfig
            {
                Enabled = false,
                Opacity = 0.05, // clamps to 0.20
                Area = DanmakuArea.ThreeQuarters,
                FontSize = 48.0, // clamps to 32
                Speed = DanmakuSpeed.Fast,
                Density = DanmakuDensity.High,
                DedupSpam = false,
                BlockedKeywords = ["  剧透 ", "剧透", "TEST", "test", ""],
            });
            Assert.True(changed);
            Assert.True(File.Exists(path));

            // Reload from disk and verify clamped & deduplicated persistence.
            var reloaded = new DanmakuConfigStore(path);
            Assert.False(reloaded.Config.Enabled);
            Assert.Equal(0.20, reloaded.Config.Opacity, 3);
            Assert.Equal(DanmakuArea.ThreeQuarters, reloaded.Config.Area);
            Assert.Equal(32.0, reloaded.Config.FontSize, 3);
            Assert.Equal(DanmakuSpeed.Fast, reloaded.Config.Speed);
            Assert.Equal(DanmakuDensity.High, reloaded.Config.Density);
            Assert.False(reloaded.Config.DedupSpam);
            Assert.Equal(["剧透", "TEST"], reloaded.Config.BlockedKeywords);

            // Corrupt JSON falls back cleanly to defaults without throwing.
            File.WriteAllText(path, "{ not valid json");
            var fallback = new DanmakuConfigStore(path);
            Assert.True(fallback.Config.Enabled);
            Assert.Equal(0.85, fallback.Config.Opacity, 3);
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
            }
        }
    }
}
