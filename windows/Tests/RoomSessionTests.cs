using Livenook.Core;
using Livenook.Core.Abstractions;
using Livenook.Core.Protocol;
using Livenook.Core.Session;
using Xunit;

namespace Livenook.Tests;

public sealed class RoomSessionTests
{
    private static (
        RoomSessionController Controller,
        FakeClock Clock,
        FakePlayback Playback,
        List<FakeRoomWorker> Workers,
        List<string> DeletedDirs
    ) CreateHarness()
    {
        var clock = new FakeClock();
        var playback = new FakePlayback();
        var workers = new List<FakeRoomWorker>();
        var deletedDirs = new List<string>();
        var dirIndex = 0;

        var controller = new RoomSessionController(
            workerFactory: () =>
            {
                var w = new FakeRoomWorker();
                workers.Add(w);
                return w;
            },
            playback: playback,
            clock: clock,
            createSessionDirectory: () => $"fake-dir-{++dirIndex}",
            deleteSessionDirectory: d => deletedDirs.Add(d)
        );

        return (controller, clock, playback, workers, deletedDirs);
    }

    [Fact]
    public async Task FullUrlAutoSwitchesSelectedSite_AndInvalidInputPreservesActivePlayback()
    {
        var (session, _, playback, workers, _) = CreateHarness();

        // Start a Bilibili room by pasting a full URL while site picker defaults to Douyin (0).
        Assert.Equal(0, session.SelectedSite);
        Assert.True(session.UpdateInputText("https://live.bilibili.com/21452505"));
        Assert.Equal(3, session.SelectedSite);
        Assert.Equal(-1, session.CurrentSite);

        Assert.True(await session.SubmitInputAsync());
        Assert.Single(workers);
        Assert.Equal("bili", workers[0].SiteCode);
        Assert.Equal("https://live.bilibili.com/21452505", workers[0].RoomAddress);
        Assert.Equal(3, session.CurrentSite);

        // User switches platform dropdown and types an invalid Bili room ID -> active room stays untouched!
        session.SelectSite(3);
        session.UpdateInputText("not_a_number");
        Assert.False(await session.SubmitInputAsync());
        Assert.Equal(RoomLink.GetErrorMessage(RoomInputError.InvalidBiliRoomId), session.LinkErrorText);
        Assert.Single(workers);
        Assert.Equal(0, workers[0].StopCount);
        Assert.Equal(3, session.CurrentSite);
        Assert.Equal(1, playback.StopCount); // only initial StopNow before starting room 1
    }

    [Fact]
    public async Task FavoriteAuthor_MatchesInputAndResolvedRoomAndSurvivesPartialRefresh()
    {
        var (session, _, _, workers, _) = CreateHarness();
        var shared = RoomLink.Parse("https://b23.tv/test")!;
        var resolved = RoomLink.Direct(3, "60006");
        Assert.True(await session.PlayRoomAsync(shared));
        workers[0].Emit("room", ("site", "bili"), ("url", resolved.Address));
        workers[0].Emit("info", ("title", "直播标题"));
        Assert.Empty(session.AuthorName);
        workers[0].Emit("info", ("name", " 测试主播 "), ("title", "直播标题"));
        Assert.True(session.IsCurrentRoom(shared));
        Assert.True(session.IsCurrentRoom(resolved));
        Assert.False(session.IsCurrentRoom(RoomLink.Direct(2, "60006")));
        Assert.False(session.IsCurrentRoom(RoomLink.Direct(3, "60007")));
        Assert.Equal("测试主播", session.AuthorName);

        workers[0].Emit("info", ("name", "  "), ("title", "新标题"));
        Assert.Equal("测试主播", session.AuthorName);
        Assert.Equal("测试主播  ·  新标题", session.RoomHeading);
        Assert.True(await session.PlayRoomAsync(RoomLink.Direct(3, "60007")));
        Assert.Empty(session.AuthorName);
        Assert.False(session.IsCurrentRoom(resolved));
    }

    [Fact]
    public async Task SameRoomSubmit_SendsRefreshWithoutRestartingWorker()
    {
        var (session, _, _, workers, _) = CreateHarness();

        session.UpdateInputText("https://www.huya.com/660000");
        Assert.True(await session.SubmitInputAsync());
        workers[0].Emit("quality", ("selected", "0"), ("options", """[["0","蓝光"]]"""), ("locked", "[]"), ("loggedIn", "0"), ("busy", "0"));
        Assert.True(session.CanReload);

        // Re-submitting the same room refreshes instead of respawning worker.
        Assert.True(await session.SubmitInputAsync());
        Assert.Single(workers);
        Assert.Contains(workers[0].SentCommands, c => c.Op == "refresh");
        Assert.True(session.IsBusy);
    }

    [Fact]
    public async Task RapidRoomSwitch_IgnoresLateEventsAndStatsFromPreviousSession()
    {
        var (session, _, playback, workers, deletedDirs) = CreateHarness();

        // Start Room A (Douyin) and kick off a pending decoder poll.
        session.UpdateInputText("https://live.douyin.com/111111");
        Assert.True(await session.SubmitInputAsync());
        var workerA = workers[0];
        workerA.Emit("room", ("site", "dy"), ("url", "https://live.douyin.com/111111"));
        workerA.Emit("info", ("name", "主播A"), ("title", "房间A"));
        workerA.Emit("media", ("name", "0123456789abcdef01234567"), ("offset", "0"), ("archive", "0"));

        var deferredStatsA = new TaskCompletionSource<PlaybackStats?>();
        playback.DeferredStats = deferredStatsA;
        var pollTaskA = session.PollDecoderAsync();

        // Switch immediately to Room B (Huya).
        session.UpdateInputText("https://www.huya.com/222222");
        Assert.True(await session.SubmitInputAsync());
        var workerB = workers[1];
        workerB.Emit("room", ("site", "hy"), ("url", "https://www.huya.com/222222"));
        workerB.Emit("info", ("name", "主播B"), ("title", "房间B"));
        workerB.Emit("quality", ("selected", "hd"), ("options", """[["hd","超清"],["sd","标清"]]"""), ("locked", "[]"), ("loggedIn", "0"), ("busy", "0"));

        // Inject late events + exit from Room A AND late error stats from Room A's media!
        workerA.Emit("info", ("name", "旧主播A"), ("title", "污染标题"));
        workerA.Emit("quality", ("selected", "bad"), ("options", """[["bad","污染画质"]]"""), ("locked", "[]"), ("loggedIn", "0"), ("busy", "0"));
        workerA.Emit("media", ("name", "fedcba9876543210fedcba98"), ("offset", "0"), ("archive", "0"));
        workerA.Emit("error", ("text", "旧房间错误"));
        workerA.TriggerExit();
        deferredStatsA.SetResult(new PlaybackStats(0, 0, HasError: true, TimeMs: 0));
        await pollTaskA;

        // Room B state must remain completely intact.
        Assert.Equal(1, session.CurrentSite);
        Assert.Equal("主播B  ·  房间B", session.RoomHeading);
        Assert.Equal("hd", session.SelectedQualityKey);
        Assert.Equal("超清", session.SelectedQualityLabel);
        Assert.True(session.IsWorkerRunning);
        Assert.DoesNotContain("fedcba9876543210fedcba98", playback.StartedPipes);
        Assert.Contains("fake-dir-1", deletedDirs);
        Assert.Single(deletedDirs);
    }

    [Fact]
    public async Task LateCommandFailureAndExit_DoNotAffectTheNextRoom()
    {
        var (session, _, _, workers, deletedDirs) = CreateHarness();
        Assert.True(await session.PlayRoomAsync(RoomLink.Direct(1, "111")));
        workers[0].Emit("room", ("site", "hy"), ("url", "https://www.huya.com/111"));
        var command = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        workers[0].PendingCommand = command.Task;
        var retry = session.RetryChatAsync();
        Assert.False(retry.IsCompleted);

        Assert.True(await session.PlayRoomAsync(RoomLink.Direct(1, "222")));
        var notice = session.NoticeText;
        command.SetException(new IOException("old worker exited"));
        await retry;
        workers[0].TriggerExit();
        Assert.Equal(notice, session.NoticeText);
        Assert.False(session.NoticeIsError);
        Assert.Equal("fake-dir-1", Assert.Single(deletedDirs));

        workers[1].TriggerExit();
        Assert.False(session.IsWorkerRunning);
        Assert.Equal(1, workers[1].StopCount);
        Assert.Equal(new[] { "fake-dir-1", "fake-dir-2" }, deletedDirs);
    }

    [Fact]
    public async Task SwitchingRooms_ResetsPlaybackAndQualityButKeepsAudioPreferences()
    {
        var (session, _, playback, workers, deleted) = CreateHarness();
        await session.SetVolumeAsync(29);
        await session.ToggleMuteAsync();
        Assert.True(await session.PlayRoomAsync(RoomLink.Direct(3, "100")));
        var worker = Assert.Single(workers);
        worker.Emit("quality", ("selected", "hd"), ("options", """[["hd","高清"]]"""), ("loggedIn", "1"));
        Assert.True(session.CanSelectQuality);
        Assert.True(session.QualityItems[^1].IsLogoutAction);
        worker.Emit("media", ("name", "0123456789abcdef01234567"), ("offset", "8000"), ("archive", "1"));
        playback.NextStats = new PlaybackStats(1280, 720, false, 500);
        await session.PollDecoderAsync();
        worker.Emit("time", ("first", "0"), ("last", "15000"), ("current", "8500"), ("state", "play"));
        session.BeginTimelineDrag();
        Assert.True(session.IsDraggingTimeline);
        await session.ReloadRoomAsync();
        Assert.True(session.IsBusy);
        Assert.False(session.CanSelectQuality);

        Assert.True(await session.PlayRoomAsync(RoomLink.Direct(1, "200")));
        Assert.Equal(1, worker.StopCount);
        Assert.Equal("fake-dir-1", Assert.Single(deleted));
        Assert.True(session.IsWorkerRunning);
        Assert.False(session.IsBusy);
        Assert.False(session.IsLoggedIn);
        Assert.False(session.CanReload);
        Assert.Empty(session.QualityItems);
        Assert.Equal("画质", session.SelectedQualityLabel);
        Assert.DoesNotContain("1280", session.QualityTooltip);
        Assert.False(session.IsDraggingTimeline);
        Assert.False(session.CanSeek);
        Assert.False(session.CanPause);
        Assert.True(session.FollowingLive);
        Assert.Null(session.LastDecodedMs);
        Assert.Equal(29, session.RememberedVolume);
        Assert.True(session.IsMuted);
    }

    [Fact]
    public async Task NewMediaInSameRoom_RejectsDecoderStatsFromPreviousMedia()
    {
        var (session, _, playback, workers, _) = CreateHarness();
        Assert.True(await session.PlayRoomAsync(RoomLink.Direct(1, "100")));
        var worker = Assert.Single(workers);
        worker.Emit("media", ("name", "0123456789abcdef01234567"));
        var pending = new TaskCompletionSource<PlaybackStats?>(TaskCreationOptions.RunContinuationsAsynchronously);
        playback.DeferredStats = pending;
        var poll = session.PollDecoderAsync();
        worker.Emit("media", ("name", "fedcba9876543210fedcba98"), ("archive", "1"), ("offset", "5000"));
        pending.SetResult(new PlaybackStats(1920, 1080, false, 1500));
        await poll;

        Assert.True(session.IsAwaitingFirstFrame);
        Assert.Equal(0u, session.DecodedWidth);
        Assert.Null(session.LastDecodedMs);
        playback.DeferredStats = null;
        playback.NextStats = new PlaybackStats(1280, 720, false, 200);
        await session.PollDecoderAsync();
        Assert.Equal(1280u, session.DecodedWidth);
        Assert.Equal(5200L, session.LastDecodedMs);
    }

    [Fact]
    public async Task KuaishouHomePicker_ConfirmAndCancelPaths()
    {
        var (session, _, _, workers, _) = CreateHarness();

        KuaishouChoiceRequest? requested = null;
        session.KuaishouChoicesRequested += r => requested = r;

        session.UpdateInputText("https://live.kuaishou.com/");
        Assert.Equal(4, session.SelectedSite);
        Assert.True(await session.SubmitInputAsync());

        workers[0].Emit(
            "chooseKS",
            ("options", """[["ks_anchor_1","主播甲","标题一"],["ks_anchor_2","主播乙",""]]""")
        );
        Assert.NotNull(requested);
        Assert.Equal(2, requested!.Candidates.Count);

        // Confirm selection.
        Assert.True(await session.ConfirmKuaishouChoiceAsync(requested.SessionId, "ks_anchor_2"));
        Assert.Null(session.PendingKuaishouChoices);
        Assert.Equal("ks_anchor_2", session.InputText);
        Assert.Equal("https://live.kuaishou.com/u/ks_anchor_2", session.CurrentInput);
        Assert.Contains(workers[0].SentCommands, c => c.Op == "chooseKS" && c.Value == "ks_anchor_2");

        // Second session: cancelling stops cleanly without sending chooseKS.
        session.UpdateInputText("https://live.kuaishou.com/");
        Assert.True(await session.SubmitInputAsync());
        requested = null;
        workers[1].Emit("chooseKS", ("options", """[["ks_anchor_9","主播丙","测试"]]"""));
        Assert.NotNull(requested);

        await session.CancelKuaishouChoiceAsync(requested!.SessionId);
        Assert.False(session.IsWorkerRunning);
        Assert.Equal(-1, session.CurrentSite);
        Assert.Empty(workers[1].SentCommands);
        Assert.True(workers[1].StopCount > 0);
    }

    [Fact]
    public async Task QualityBinding_DeduplicatesLockedSingleTierAndFailedSwitchPreservesOld()
    {
        var (session, _, _, workers, _) = CreateHarness();

        session.UpdateInputText("https://live.bilibili.com/10001");
        Assert.True(await session.SubmitInputAsync());
        var worker = workers[0];

        LockedQualityAction? lockedAction = null;
        session.LockedQualityClicked += a => lockedAction = a;

        // Deduplication + locked tier + busy=0.
        worker.Emit(
            "quality",
            ("selected", "q2"),
            ("options", """[["q1","原画 · 1080P"],["q2","原画 · 备用"],["q3","蓝光 · 4K"]]"""),
            ("locked", """["q3"]"""),
            ("loggedIn", "0"),
            ("busy", "0")
        );

        Assert.Equal(3, session.QualityItems.Count);
        Assert.Equal("原画", session.QualityItems[0].DisplayLabel);
        Assert.Equal("原画（备用）", session.QualityItems[1].DisplayLabel);
        Assert.Equal("蓝光（登录后解锁）", session.QualityItems[2].DisplayLabel);
        Assert.Equal("q2", session.SelectedQualityKey);
        Assert.Equal("原画（备用）", session.SelectedQualityLabel);
        Assert.False(session.IsSingleQuality);
        Assert.True(session.CanSelectQuality);

        // Clicking locked tier fires callback and sends NO quality command.
        Assert.False(await session.SelectQualityAsync("q3"));
        Assert.NotNull(lockedAction);
        Assert.Equal("bili", lockedAction!.SiteCode);
        Assert.Equal("q3", lockedAction.QualityKey);
        Assert.Equal("蓝光", lockedAction.QualityName);
        Assert.Empty(worker.SentCommands);
        Assert.Equal("q2", session.SelectedQualityKey);

        // Manual switch to q1 sends command, then fails -> bridge sends error + old quality selected.
        Assert.True(await session.SelectQualityAsync("q1"));
        Assert.Contains(worker.SentCommands, c => c.Op == "quality" && c.Value == "q1");
        worker.Emit("quality", ("selected", "q2"), ("options", """[["q1","原画 · 1080P"],["q2","原画 · 备用"]]"""), ("locked", "[]"), ("loggedIn", "0"), ("busy", "1"));
        Assert.True(session.IsBusy);
        Assert.False(session.CanSelectQuality);

        worker.Emit("error", ("text", "切换清晰度失败，已保持原画质"));
        worker.Emit("quality", ("selected", "q2"), ("options", """[["q1","原画 · 1080P"],["q2","原画 · 备用"]]"""), ("locked", "[]"), ("loggedIn", "0"), ("busy", "0"));
        Assert.False(session.IsBusy);
        Assert.Equal("q2", session.SelectedQualityKey);

        // Single-tier mode hides dropdown arrow and disables selection.
        worker.Emit("quality", ("selected", "only"), ("options", """[["only","原画"]]"""), ("locked", "[]"), ("loggedIn", "0"), ("busy", "0"));
        Assert.True(session.IsSingleQuality);
        Assert.False(session.CanSelectQuality);
        Assert.Equal("only", session.SelectedQualityKey);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MediaAndRawEvents_SucceedInEitherOrder(bool rawFirst)
    {
        var (session, _, playback, workers, _) = CreateHarness();

        session.UpdateInputText("https://www.douyu.com/99999");
        Assert.True(await session.SubmitInputAsync());
        var worker = workers[0];

        if (rawFirst)
        {
            worker.Emit("raw");
            worker.Emit("media", ("name", "aabbccddeeff001122334455"), ("offset", "0"), ("archive", "0"));
        }
        else
        {
            worker.Emit("media", ("name", "aabbccddeeff001122334455"), ("offset", "0"), ("archive", "0"));
            worker.Emit("raw");
        }

        Assert.Single(playback.StartedPipes);
        Assert.Equal("aabbccddeeff001122334455", playback.StartedPipes[0]);
        Assert.True(session.IsDirectPlayback);
        Assert.True(session.IsActiveMedia);
        Assert.True(session.IsAwaitingFirstFrame);
        Assert.Equal("该格式不支持回看", session.HistoryText);

        playback.NextStats = new PlaybackStats(1920, 1080, HasError: false, TimeMs: 1200);
        await session.PollDecoderAsync();

        Assert.False(session.IsAwaitingFirstFrame);
        Assert.True(session.CanPause);
        Assert.Equal(1920u, session.DecodedWidth);
        Assert.Equal(1080u, session.DecodedHeight);
        Assert.Contains("1920×1080", session.QualityTooltip);
        Assert.Equal(string.Empty, session.NoticeText);
    }

    [Fact]
    public async Task LiveStall_RequiresIncomingDataAndLimitsRecoveryAcrossNewPipes()
    {
        var (session, clock, playback, workers, _) = CreateHarness();
        await session.PlayRoomAsync(RoomLink.Direct(1, "100"));
        var worker = workers.Single();
        const string pipe = "0123456789abcdef01234567";
        for (var i = 0; i < 3; i++)
        {
            worker.Emit("media", ("name", pipe), ("offset", "0"), ("archive", "0"));
            playback.NextStats = new PlaybackStats(1280, 720, false, 100, ReceivedBytes: 1000);
            await session.PollDecoderAsync();
            clock.AdvanceSeconds(14);
            await session.PollDecoderAsync();
            Assert.Equal(Math.Min(i, 2), worker.SentCommands.Count);
            playback.NextStats = new PlaybackStats(1280, 720, false, 100, ReceivedBytes: 2000);
            await session.PollDecoderAsync();
            await session.PollDecoderAsync();
        }
        Assert.Equal(new[] { BridgeCommand.SeekToLive(), BridgeCommand.RecoverMedia(pipe) }, worker.SentCommands);

        clock.AdvanceSeconds(30);
        playback.NextStats = new PlaybackStats(1280, 720, false, 31000, ReceivedBytes: 4000);
        await session.PollDecoderAsync();
        clock.AdvanceSeconds(14);
        playback.NextStats = new PlaybackStats(1280, 720, false, 31000, ReceivedBytes: 6000);
        await session.PollDecoderAsync();
        Assert.Equal(3, worker.SentCommands.Count);
    }

    [Theory]
    [InlineData("archive")]
    [InlineData("pause")]
    [InlineData("drag")]
    [InlineData("ended")]
    [InlineData("busy")]
    [InlineData("raw-eof")]
    public async Task LiveStall_DoesNotInterruptUserOrRaceNetworkRecovery(string mode)
    {
        var (session, clock, playback, workers, _) = CreateHarness();
        await session.PlayRoomAsync(RoomLink.Direct(1, "100"));
        var worker = workers.Single();
        worker.Emit("media", ("name", "0123456789abcdef01234567"), ("archive", mode == "archive" ? "1" : "0"));
        playback.NextStats = new PlaybackStats(1280, 720, false, 100);
        await session.PollDecoderAsync();
        worker.Emit("time", ("first", "0"), ("last", "3000"), ("current", "100"),
            ("state", "play"), ("ended", mode == "ended" ? "1" : "0"));
        switch (mode)
        {
            case "pause": await session.TogglePauseAsync(); break;
            case "drag": session.BeginTimelineDrag(); break;
            case "busy": worker.Emit("quality", ("options", "[]"), ("busy", "1")); break;
            case "raw-eof": worker.Emit("raw"); break;
        }
        clock.AdvanceSeconds(20);
        playback.NextStats = new PlaybackStats(1280, 720, false, 100, 2048, 128, mode == "raw-eof");
        await session.PollDecoderAsync();
        Assert.Empty(worker.SentCommands);
    }

    [Fact]
    public async Task TimelineTicks_UseLightweightNotificationAndLongOffsets()
    {
        var (session, _, playback, workers, _) = CreateHarness();
        await session.PlayRoomAsync(RoomLink.Direct(1, "100"));
        var worker = workers.Single();
        worker.Emit("media", ("name", "0123456789abcdef01234567"), ("offset", "2500000000"), ("archive", "1"));
        playback.NextStats = new PlaybackStats(1280, 720, false, 1100);
        await session.PollDecoderAsync();
        var full = 0;
        var timeline = 0;
        session.StateChanged += () => full++;
        session.TimelineChanged += () => timeline++;
        worker.Emit("time", ("first", "2499999000"), ("last", "2500002000"),
            ("current", "2500001200"), ("state", "play"));
        Assert.Equal(2500001100L, session.CurrentTimeMs);
        Assert.Equal(1, timeline);
        Assert.Equal(0, full);
    }

    [Fact]
    public async Task FailedRefresh_ClearsBusyAndKeepsSelectedQuality()
    {
        var (session, _, _, workers, _) = CreateHarness();
        await session.PlayRoomAsync(RoomLink.Direct(1, "100"));
        var worker = workers.Single();
        worker.Emit("room", ("site", "hy"), ("url", "https://www.huya.com/100"));
        worker.Emit("quality", ("options", """[["hd","高清"]]"""), ("selected", "hd"));
        worker.PendingCommand = Task.FromException(new IOException());
        await session.ReloadRoomAsync();
        Assert.True(session.CanReload);
        Assert.False(session.IsBusy);
        Assert.True(session.NoticeIsError);
        Assert.Equal("hd", session.SelectedQualityKey);
        Assert.Equal("聊天刷新失败", session.ChatPlaceholderTitle);
    }

    [Fact]
    public async Task RefreshWithoutChat_KeepsMissingRoomNumberHint()
    {
        var (session, _, _, workers, _) = CreateHarness();
        await session.PlayRoomAsync(RoomLink.Parse("https://b23.tv/test")!);
        var worker = workers.Single();
        worker.Emit("room", ("site", "bili"), ("url", ""));
        worker.Emit("quality", ("options", """[["hd","高清"]]"""), ("selected", "hd"));
        Assert.False(session.CanRetryChat);
        await session.RetryChatAsync();
        Assert.Empty(worker.SentCommands);
        await session.ReloadRoomAsync();
        Assert.Equal("refresh", Assert.Single(worker.SentCommands).Op);
        Assert.Empty(session.ChatStatusText);
        Assert.Contains("网页房间号", session.ChatPlaceholderTitle);
    }

    [Fact]
    public async Task ChatPlaceholder_TracksConnectionRetryAndRecoveryWithoutRestartingPlayback()
    {
        var (session, _, _, workers, _) = CreateHarness();
        var room = RoomLink.Direct(1, "100");
        await session.PlayRoomAsync(room);
        var worker = workers.Single();
        worker.Emit("room", ("site", "hy"), ("url", room.Address));
        worker.Emit("media", ("name", "0123456789abcdef01234567"), ("offset", "0"), ("archive", "0"));
        var mediaId = session.MediaId;
        Assert.Equal("正在连接聊天…", session.ChatPlaceholderTitle);
        worker.Emit("chatStatus", ("text", ""));
        Assert.Empty(session.ChatStatusText);
        Assert.Equal("等待第一条消息", session.ChatPlaceholderTitle);
        worker.Emit("chatStatus", ("text", "主播当前未开播"));
        Assert.Equal("主播当前未开播", session.ChatPlaceholderTitle);
        worker.Emit("chatStatus", ("text", "聊天连接中断，正在自动重连…"));
        Assert.Equal("聊天连接中断，正在自动重连…", session.ChatPlaceholderTitle);
        worker.Emit("chatError");
        Assert.Equal("聊天连接已断开", session.ChatPlaceholderTitle);
        Assert.Contains("重连聊天", session.ChatPlaceholderHint);

        worker.PendingCommand = Task.FromException(new IOException());
        await session.RetryChatAsync();
        Assert.Equal("聊天重连失败", session.ChatPlaceholderTitle);
        worker.PendingCommand = null;
        await session.RetryChatAsync();
        Assert.Equal("正在重连聊天…", session.ChatPlaceholderTitle);
        Assert.Equal(mediaId, session.MediaId);
        Assert.Equal(new[] { "chat", "chat" }, worker.SentCommands.Select(c => c.Op));

        var updates = 0;
        session.StateChanged += () => updates++;
        worker.Emit("msg", ("text", " "));
        Assert.NotEmpty(session.ChatStatusText);
        worker.Emit("msg", ("text", "第一条"));
        worker.Emit("msg", ("text", "第二条"));
        Assert.Empty(session.ChatStatusText);
        Assert.DoesNotContain("重连", session.ChatPlaceholderHint);
        Assert.Equal(1, updates);

        await session.PlayRoomAsync(RoomLink.Direct(1, "200"));
        worker.Emit("chatError");
        Assert.Empty(session.ChatStatusText);
        Assert.Equal("正在连接直播间", session.ChatPlaceholderTitle);
    }

    [Fact]
    public async Task ChatBurst_QueuesOneUiCallbackPerRoomAndRejectsStaleMessages()
    {
        var callbacks = new Queue<Action>();
        var workers = new Queue<FakeRoomWorker>([new FakeRoomWorker(), new FakeRoomWorker()]);
        var old = workers.Peek();
        var session = new RoomSessionController(workers.Dequeue, new FakePlayback(), new FakeClock(),
            () => "test", _ => { }, dispatchToUi: callbacks.Enqueue);
        var received = new List<string>();
        session.ChatMessageReceived += msg => received.Add(msg.Text);
        await session.PlayRoomAsync(RoomLink.Direct(1, "100"));
        old.Emit("msg", ("text", "old"));
        var current = workers.Peek();
        await session.PlayRoomAsync(RoomLink.Direct(1, "200"));
        for (var i = 0; i < 2000; i++)
        {
            current.Emit("msg", ("text", i.ToString()));
        }
        Assert.Equal(2, callbacks.Count);
        foreach (var callback in callbacks)
        {
            callback();
        }
        Assert.Equal(1500, received.Count);
        Assert.Equal("500", received.First());
        Assert.Equal("1999", received.Last());

        callbacks.Clear();
        current.Emit("msg", ("text", "before"));
        current.Emit("chatError");
        current.Emit("msg", ("text", "after"));
        Assert.Single(callbacks)();
        Assert.Empty(session.ChatStatusText);
        Assert.Equal("after", received.Last());
    }

    [Fact]
    public async Task DecoderPolling_ReportsSlowFrameAndDecodeError()
    {
        var (session, clock, playback, workers, _) = CreateHarness();

        session.UpdateInputText("https://live.douyin.com/555555");
        Assert.True(await session.SubmitInputAsync());
        workers[0].Emit("media", ("name", "111122223333444455556666"), ("offset", "0"), ("archive", "0"));

        playback.NextStats = new PlaybackStats(0, 0, HasError: false, TimeMs: 0);
        clock.AdvanceSeconds(13);
        await session.PollDecoderAsync();
        Assert.True(session.NoticeIsError);
        Assert.Contains("画面加载较慢", session.NoticeText);

        playback.NextStats = new PlaybackStats(0, 0, HasError: true, TimeMs: 0);
        await session.PollDecoderAsync();
        Assert.False(session.IsActiveMedia);
        Assert.Contains("当前流无法解码", session.NoticeText);
    }

    [Fact]
    public async Task InvalidEvent_StopsSessionAndDisplaysInlineLinkError()
    {
        var (session, _, _, workers, deletedDirs) = CreateHarness();

        session.UpdateInputText("https://www.huya.com/notfoundroom");
        Assert.True(await session.SubmitInputAsync());

        workers[0].Emit("invalid", ("text", "直播间不存在或地址无效"));
        Assert.False(session.IsWorkerRunning);
        Assert.Equal(-1, session.CurrentSite);
        Assert.Equal("直播间不存在或地址无效", session.NoticeText);
        Assert.Equal("直播间不存在或地址无效", session.LinkErrorText);
        Assert.Contains("fake-dir-1", deletedDirs);
    }

    [Fact]
    public async Task PlayerPreferences_RestoreSeparateWindowsAndPreMuteVolume()
    {
        var path = Path.Combine(Path.GetTempPath(), $"livenook-settings-{Guid.NewGuid():N}.json");
        try
        {
            Assert.Equal(PlayerPreferences.DefaultVolume, PlayerPreferences.Load(path).RememberedVolume);
            var settings = new PlayerPreferences
            {
                RememberedVolume = 37,
                IsMuted = true,
                NormalWindow = new WindowBounds(30, 80, 1050, 680),
                IsMaximized = true,
                MiniWindow = new WindowBounds(-900, 60, 640, 360),
            };
            settings.Save(path);
            var loaded = PlayerPreferences.Load(path);
            Assert.Equal(settings, loaded);

            var playback = new FakePlayback();
            await using var session = new RoomSessionController(
                () => null, playback, new FakeClock(),
                rememberedVolume: loaded.RememberedVolume, isMuted: loaded.IsMuted
            );
            Assert.True(session.IsMuted);
            Assert.Equal(0, session.Volume);
            await session.ToggleMuteAsync();
            Assert.Equal(37, session.Volume);
            Assert.Equal((37, false), playback.LastSound);

            File.WriteAllText(path, "{");
            Assert.Equal(new PlayerPreferences(), PlayerPreferences.Load(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void WindowBounds_KeepVisibleOnNegativeCoordinatesOrAfterDisplayRemoval()
    {
        var mini = new WindowBounds(-900, 60, 640, 360);
        Assert.Equal(mini, mini.FitInside(new WindowBounds(-1920, 0, 1920, 1040)));
        var remaining = new WindowBounds(0, 40, 1280, 680);
        Assert.Equal(new WindowBounds(0, 60, 640, 360), mini.FitInside(remaining));
        Assert.Equal(remaining, new WindowBounds(20, 90, 1920, 1080).FitInside(remaining));
        Assert.Equal(new WindowBounds(640, 360, 640, 360), new WindowBounds(1920, 800, 640, 360).FitInside(remaining));
    }

    [Fact]
    public async Task AudioAndPauseControls_SyncWithPlayback()
    {
        var (session, _, playback, workers, _) = CreateHarness();

        await session.SetVolumeAsync(42);
        Assert.Equal(42, session.Volume);
        Assert.False(session.IsMuted);
        Assert.Equal((42, false), playback.LastSound);

        await session.ToggleMuteAsync();
        Assert.True(session.IsMuted);
        Assert.Equal(0, session.Volume);
        Assert.Equal((0, true), playback.LastSound);

        await session.ToggleMuteAsync();
        Assert.False(session.IsMuted);
        Assert.Equal(42, session.Volume);
        Assert.Equal((42, false), playback.LastSound);

        session.UpdateInputText("https://www.huya.com/123456");
        Assert.True(await session.SubmitInputAsync());
        workers[0].Emit("raw");
        workers[0].Emit("media", ("name", "1234567890abcdef12345678"), ("offset", "0"), ("archive", "0"));
        playback.NextStats = new PlaybackStats(1280, 720, HasError: false, TimeMs: 500);
        await session.PollDecoderAsync();

        await session.TogglePauseAsync();
        Assert.True(session.IsPaused);
        Assert.Equal("已暂停", session.PositionText);
        Assert.Equal(true, playback.LastPaused);

        await session.TogglePauseAsync();
        Assert.False(session.IsPaused);
        Assert.Equal("直播中", session.PositionText);
        Assert.Equal(false, playback.LastPaused);
    }
}
