using System.Text;
using Livenook.Core;
using Livenook.Core.Abstractions;
using Livenook.Core.Auth;
using Livenook.Core.Favorites;
using Livenook.Core.Protocol;
using Livenook.Core.Session;
using Livenook.Platform;
using Xunit;

namespace Livenook.Tests;

public sealed class FavoritesAndAuthTests
{
    private sealed class FakeStatusWorker : IStatusCheckerWorker
    {
        private Action<StatusResult>? _onResult;
        private Action? _onCompleted;
        public Task? PendingStop { get; set; }
        public IReadOnlyList<string> RequestedAddresses { get; private set; } = Array.Empty<string>();
        public int StopCount { get; private set; }

        public Task RunAsync(
            IReadOnlyList<string> addresses,
            Action<StatusResult> onResult,
            Action onCompleted,
            CancellationToken cancellationToken
        )
        {
            RequestedAddresses = addresses;
            _onResult = onResult;
            _onCompleted = onCompleted;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            StopCount++;
            return PendingStop ?? Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public void EmitResult(string address, BroadcastStatus status, string author = "") =>
            _onResult?.Invoke(new StatusResult(address, status, author));

        public void Complete() => _onCompleted?.Invoke();
    }

    private sealed class FakeAuthWorker : IAuthWorker
    {
        private Action<BridgeEvent>? _onEvent;
        private Action? _onExited;
        public bool IsRunning { get; private set; }
        public List<AuthCommand> SentCommands { get; } = [];
        public Task? PendingStop { get; set; }
        public int StopCount { get; private set; }

        public Task StartAsync(
            string siteCode,
            Action<BridgeEvent> onEvent,
            Action onExited,
            CancellationToken cancellationToken
        )
        {
            IsRunning = true;
            _onEvent = onEvent;
            _onExited = onExited;
            return Task.CompletedTask;
        }

        public Task SendCommandAsync(AuthCommand command, CancellationToken cancellationToken)
        {
            SentCommands.Add(command);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            IsRunning = false;
            StopCount++;
            return PendingStop ?? Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public void Emit(string kind, params (string Key, string Value)[] fields)
        {
            var dict = new Dictionary<string, string>(StringComparer.Ordinal) { ["kind"] = kind };
            foreach (var (k, v) in fields)
            {
                dict[k] = v;
            }

            _onEvent?.Invoke(new BridgeEvent(kind, dict));
        }

        public void TriggerExit()
        {
            IsRunning = false;
            _onExited?.Invoke();
        }
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"address":"https://www.huya.com/200"}""")]
    [InlineData("""{"name":null,"address":"https://www.huya.com/200"}""")]
    [InlineData("""{"name":"缺少地址"}""")]
    [InlineData("""{"name":"地址为空","address":"  "}""")]
    [InlineData("""{"name":"无效地址","address":"invalid"}""")]
    public void RoomLibrary_RejectsEntireFileWhenOneEntryIsDamaged(string badEntry)
    {
        var dir = Directory.CreateTempSubdirectory("livenook-favorites-");
        try
        {
            var path = Path.Combine(dir.FullName, RoomLibrary.FileName);
            var original = Encoding.UTF8.GetBytes(
                $$"""[{"name":"保留","address":"https://www.huya.com/100"},{{badEntry}}]"""
            );
            File.WriteAllBytes(path, original);
            var library = new RoomLibrary(path);
            Assert.NotNull(library.LoadError);
            Assert.Empty(library.Rooms);
            var room = RoomLink.Direct(1, "100");
            Assert.Throws<InvalidOperationException>(() => library.Update(room, "新名称"));
            Assert.Throws<InvalidOperationException>(() => library.Update(room, null));
            Assert.Equal(original, File.ReadAllBytes(path));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("https://b23.tv/test")]
    [InlineData("https://v.douyin.com/test/")]
    [InlineData("https://v.kuaishou.com/test/")]
    public async Task FavoriteInput_UsesResolvedRoomUnlessOriginalShortLinkWasSaved(string url)
    {
        var dir = Directory.CreateTempSubdirectory("livenook-favorites-");
        try
        {
            var library = new RoomLibrary(Path.Combine(dir.FullName, RoomLibrary.FileName));
            var worker = new FakeRoomWorker();
            var session = new RoomSessionController(() => worker, new FakePlayback(), new FakeClock(), () => "test", _ => { });
            var shared = RoomLink.Parse(url)!;
            var resolved = RoomLink.Direct(shared.Site, "60006");
            Assert.True(await session.PlayRoomAsync(shared));
            Assert.Equal(shared, session.GetInputLink(library));
            worker.Emit("room", ("site", worker.SiteCode!), ("url", resolved.Address));
            Assert.Equal(resolved, session.GetInputLink(library));
            library.Update(session.GetInputLink(library)!, "正式地址");
            Assert.Equal("正式地址", library.FindRoom(session.GetInputLink(library))?.Name);
            library.Update(session.GetInputLink(library)!, null);
            Assert.Empty(library.Rooms);

            library.Update(shared, "旧收藏");
            library.Update(session.GetInputLink(library)!, "改名");
            Assert.Equal("改名", Assert.Single(library.Rooms).Name);
            Assert.Equal(shared, session.GetInputLink(library));
            Assert.Equal(resolved, session.InputLink);
            library.Update(session.GetInputLink(library)!, null);
            Assert.Empty(library.Rooms);
            Assert.Equal(resolved, session.GetInputLink(library));
            session.SelectSite(1);
            Assert.Null(session.GetInputLink(library));
            session.UpdateInputText("60007");
            Assert.Equal(RoomLink.Direct(1, "60007"), session.GetInputLink(library));
            session.UpdateInputText(RoomLink.KuaishouHome);
            Assert.Null(session.GetInputLink(library));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void RoomLibrary_AtomicCrud_AndCorruptFileProtection()
    {
        var dir = Path.Combine(Path.GetTempPath(), "livenook-fav-test-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, RoomLibrary.FileName);
        try
        {
            var lib = new RoomLibrary(path);
            Assert.Null(lib.LoadError);
            Assert.Empty(lib.Rooms);

            var bili = RoomLink.Direct(3, "21452505");
            var huya = RoomLink.Direct(1, "660000");

            lib.Update(bili, "  测试\n主播  ");
            lib.Update(huya, "");
            Assert.Equal(2, lib.Rooms.Count);
            Assert.Equal("虎牙 660000", lib.Rooms[0].Name);
            Assert.Equal("测试 主播", lib.Rooms[1].Name);

            // Reload from disk.
            var reloaded = new RoomLibrary(path);
            Assert.Equal(2, reloaded.Rooms.Count);
            Assert.Equal("测试 主播", reloaded.FindRoom(bili)?.Name);

            // Rename & remove.
            reloaded.Update(bili, new string('X', 80));
            Assert.Equal(RoomLibrary.MaxRoomNameLength, reloaded.FindRoom(bili)!.Name.Length);
            reloaded.Update(huya, null);
            Assert.Single(reloaded.Rooms);

            // Corrupt file must NOT be overwritten on write attempts!
            const string corruptPayload = "{ broken json content";
            File.WriteAllText(path, corruptPayload, new UTF8Encoding(false));
            var corruptLib = new RoomLibrary(path);
            Assert.NotNull(corruptLib.LoadError);
            Assert.Throws<InvalidOperationException>(() => corruptLib.Update(bili, "should fail"));
            Assert.Equal(corruptPayload, File.ReadAllText(path, new UTF8Encoding(false)));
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

    [Fact]
    public async Task StatusChecksController_60sCache_Progress_UnknownFallback_AndLiveSort()
    {
        var clock = new FakeClock();
        var workers = new List<FakeStatusWorker>();
        var controller = new StatusChecksController(
            () =>
            {
                var w = new FakeStatusWorker();
                workers.Add(w);
                return w;
            },
            clock
        );

        var rooms = new List<SavedRoom>
        {
            new("房1", "https://live.douyin.com/111"),
            new("房2", "https://www.huya.com/222"),
            new("房3", "https://live.bilibili.com/333"),
        };

        Assert.True(await controller.RefreshAsync(rooms, force: false));
        Assert.Single(workers);
        Assert.True(controller.IsBusy);
        Assert.Equal(3, controller.Total);

        workers[0].EmitResult("https://www.huya.com/999", BroadcastStatus.Live);
        Assert.Equal(0, controller.Progress);
        Assert.Equal(3, controller.Total);
        workers[0].EmitResult("https://live.douyin.com/111", BroadcastStatus.Offline);
        workers[0].EmitResult("https://live.bilibili.com/333", BroadcastStatus.Live, "测试主播");
        Assert.Equal("测试主播", controller.GetAuthor("https://live.bilibili.com/333"));
        Assert.Empty(controller.GetAuthor("https://live.douyin.com/111"));
        Assert.Equal(2, controller.Progress);

        // Complete without emitting room 2 -> room 2 becomes Unknown.
        workers[0].Complete();
        workers[0].EmitResult("https://www.huya.com/222", BroadcastStatus.Live, "迟到的结果");
        Assert.Empty(controller.GetAuthor("https://www.huya.com/222"));
        Assert.False(controller.IsBusy);
        Assert.Equal(BroadcastStatus.Unknown, controller.GetStatus("https://www.huya.com/222"));

        // Live-pinned sort places Live room first, preserving order of non-live rooms.
        var sorted = controller.SortRooms(rooms);
        Assert.Equal("https://live.bilibili.com/333", sorted[0].Address);
        Assert.Equal("https://live.douyin.com/111", sorted[1].Address);
        Assert.Equal("https://www.huya.com/222", sorted[2].Address);

        // Within 60s TTL -> non-forced refresh is skipped.
        clock.AdvanceSeconds(30);
        Assert.False(await controller.RefreshAsync(rooms, force: false));
        Assert.Single(workers);

        // Force refresh bypasses TTL.
        Assert.True(await controller.RefreshAsync(rooms, force: true));
        Assert.Equal(2, workers.Count);
    }

    [Fact]
    public async Task StatusChecks_SupersededRefreshCannotReplaceNewerBatchAfterSlowStop()
    {
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new FakeStatusWorker { PendingStop = stop.Task };
        var latest = new FakeStatusWorker();
        var workers = new Queue<FakeStatusWorker>([first, latest]);
        await using var controller = new StatusChecksController(workers.Dequeue, new FakeClock());

        Assert.True(await controller.RefreshAsync([new SavedRoom("A", "https://www.huya.com/111")]));
        var superseded = controller.RefreshAsync([new SavedRoom("B", "https://www.huya.com/222")]);
        Assert.False(superseded.IsCompleted);
        Assert.True(await controller.RefreshAsync([new SavedRoom("C", "https://www.huya.com/333")]));
        stop.SetResult();
        Assert.False(await superseded);

        first.Complete();
        Assert.True(controller.IsBusy);
        Assert.Equal("https://www.huya.com/333", Assert.Single(latest.RequestedAddresses));
        latest.Complete();
        Assert.False(controller.IsBusy);
    }

    [Fact]
    public async Task QrLogin_CancelWhileReplacingWorkerDoesNotRestartLogin()
    {
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new FakeAuthWorker { PendingStop = stop.Task };
        var replacement = new FakeAuthWorker();
        var workers = new Queue<FakeAuthWorker>([first, replacement]);
        await using var controller = new QrLoginController("bili", "哔哩哔哩", "", "", false, null, workers.Dequeue);
        await controller.StartAsync();

        var restart = controller.StartAsync();
        Assert.False(restart.IsCompleted);
        await controller.CancelAsync();
        stop.SetResult();
        await restart;

        Assert.Equal(QrLoginPhase.Cancelled, controller.Phase);
        Assert.Single(workers);
        Assert.False(replacement.IsRunning);
    }

    [Fact]
    public async Task QrLoginController_HandlesQrScannedExpiredRefreshDoneAndCancel()
    {
        var workers = new List<FakeAuthWorker>();
        var controller = new QrLoginController(
            "bili",
            "哔哩哔哩",
            "10000",
            "原画",
            boundToRoom: true,
            boundSessionId: Guid.NewGuid(),
            workerFactory: () =>
            {
                var w = new FakeAuthWorker();
                workers.Add(w);
                return w;
            }
        );

        string? receivedPayload = null;
        controller.Succeeded += p => receivedPayload = p;

        await controller.StartAsync();
        Assert.Single(workers);
        workers[0].Emit("qr", ("url", "https://passport.bilibili.com/h5-app/passport/login/scan?qrcode_key=demo"), ("text", "请扫码"));
        Assert.Equal(QrLoginPhase.Ready, controller.Phase);
        Assert.True(controller.CanRefresh);

        workers[0].Emit("status", ("state", "scanned"), ("text", "已扫码，请在手机上确认"));
        Assert.Equal(QrLoginPhase.Scanned, controller.Phase);

        workers[0].Emit("status", ("state", "expired"), ("text", "二维码已过期"));
        Assert.Equal(QrLoginPhase.Expired, controller.Phase);
        Assert.True(controller.ShowExpiredOverlay);

        await controller.RefreshAsync();
        Assert.Contains(workers[0].SentCommands, c => c.Op == "refresh");

        workers[0].Emit("done", ("payload", """{"cookie":"SESSDATA=demo","name":"测试号"}"""));
        Assert.Equal(QrLoginPhase.Succeeded, controller.Phase);
        Assert.Contains("SESSDATA=demo", receivedPayload);

        // Cancel sends AuthCommand.Cancel() on an active session.
        var cancelWorker = new FakeAuthWorker();
        var cancelCtrl = new QrLoginController("douyu", "斗鱼", "", "", false, null, () => cancelWorker);
        await cancelCtrl.StartAsync();
        await cancelCtrl.CancelAsync();
        Assert.Equal(QrLoginPhase.Cancelled, cancelCtrl.Phase);
        Assert.Contains(cancelWorker.SentCommands, c => c.Op == "cancel");
        Assert.Equal(1, cancelWorker.StopCount);
    }

    [Fact]
    public async Task DpapiAccountStore_EncryptsCurrentUserAndIntegratesWithRoomSession()
    {
        var dir = Path.Combine(Path.GetTempPath(), "livenook-dpapi-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new DpapiAccountStore(dir);
            const string secretPayload = """{"cookie":"SESSDATA=super_secret_token_value","name":"演示用户"}""";

            Assert.True(store.Save("bili", secretPayload));
            Assert.False(store.Save("dy", secretPayload));
            Assert.Null(store.Load("dy"));
            Assert.False(store.Clear("dy"));
            Assert.Equal(2, ProtocolContracts.SupportedAuthSites.Count);
            Assert.Contains("bili", ProtocolContracts.SupportedAuthSites);
            Assert.Contains("douyu", ProtocolContracts.SupportedAuthSites);
            Assert.True(store.IsLoggedIn("bili"));
            Assert.Equal("演示用户", store.GetAccountName("bili"));

            // On-disk file must be DPAPI ciphertext, never plaintext!
            var diskBytes = File.ReadAllBytes(store.FilePathFor("bili"));
            Assert.DoesNotContain("super_secret_token_value", Encoding.UTF8.GetString(diskBytes));

            // Fresh store instance decrypts identically for the same Windows user.
            var reloaded = new DpapiAccountStore(dir);
            Assert.Equal(secretPayload, reloaded.Load("bili"));
            Assert.Equal("演示用户", reloaded.GetAccountName("bili"));

            // Session receives stored auth on start, silently renews on `auth` event, and clears on logout.
            var worker = new FakeRoomWorker();
            var session = new RoomSessionController(
                () => worker,
                new FakePlayback(),
                new FakeClock(),
                () => "fake-auth-dir",
                _ => { },
                accountStore: reloaded
            );
            session.UpdateInputText("https://live.bilibili.com/21452505");
            Assert.True(await session.SubmitInputAsync());
            Assert.Equal(secretPayload, worker.InitialAuthJson);

            // The account menu relies on a single notification after each storage change.
            var loggedIn = new List<bool>();
            session.AuthEventReceived += update => loggedIn.Add(reloaded.IsLoggedIn(update.SiteCode));
            const string renewed = """{"cookie":"SESSDATA=renewed_token","name":"演示用户"}""";
            worker.Emit("auth", ("site", "bili"), ("payload", renewed));
            Assert.Equal(renewed, reloaded.Load("bili"));
            Assert.True(Assert.Single(loggedIn));

            await session.LogoutAccountAsync("bili");
            Assert.False(reloaded.IsLoggedIn("bili"));
            Assert.Equal(new[] { true, false }, loggedIn);
            Assert.False(File.Exists(store.FilePathFor("bili")));
            Assert.Contains(worker.SentCommands, c => c.Op == "auth" && c.Value == string.Empty);

            // A late login can update the account, but must not apply its requested tier to another room.
            var previousSession = session.SessionId;
            Assert.True(await session.PlayRoomAsync(RoomLink.Direct(3, "200")));
            await session.ApplyAccountLoginAsync("bili", renewed, "hd", previousSession);
            Assert.Equal(new[] { true, false, true }, loggedIn);
            Assert.Single(worker.SentCommands);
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

    [Fact]
    public async Task AccountStorageFailure_PreservesCredentialsAndDoesNotNotifyOrSync()
    {
        var dir = Directory.CreateTempSubdirectory("livenook-dpapi-");
        try
        {
            var store = new DpapiAccountStore(dir.FullName);
            const string original = """{"name":"原账号"}""";
            const string replacement = """{"name":"新账号"}""";
            Assert.True(store.Save("bili", original));
            Assert.False(store.Save("bili", " "));
            Assert.Equal(original, store.Load("bili"));

            var worker = new FakeRoomWorker();
            var session = new RoomSessionController(() => worker, new FakePlayback(), new FakeClock(),
                () => "test", _ => { }, accountStore: store);
            var updates = new List<AuthUpdateEvent>();
            session.AuthEventReceived += updates.Add;
            Assert.True(await session.PlayRoomAsync(RoomLink.Direct(3, "60006")));
            using (File.Open(store.FilePathFor("bili"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                await session.ApplyAccountLoginAsync("bili", replacement, "hd");
                Assert.True(session.NoticeIsError);
                Assert.Contains("无法保存", session.NoticeText);
                await session.LogoutAccountAsync("bili");
                Assert.True(session.NoticeIsError);
                Assert.Contains("无法清除", session.NoticeText);

                worker.Emit("auth", ("site", "bili"), ("payload", replacement));
                Assert.Contains("无法保存", session.NoticeText);
                worker.Emit("auth", ("site", "bili"), ("payload", ""));
                Assert.Contains("无法清除", session.NoticeText);
                Assert.Equal(original, store.Load("bili"));
                Assert.Empty(updates);
                Assert.Empty(worker.SentCommands);
            }

            Assert.Equal(original, new DpapiAccountStore(dir.FullName).Load("bili"));
            worker.Emit("auth", ("site", "bili"));
            Assert.Equal(original, store.Load("bili"));
            worker.Emit("auth", ("site", "douyu"), ("payload", replacement));
            Assert.False(store.IsLoggedIn("douyu"));
            Assert.Empty(updates);

            await session.ApplyAccountLoginAsync("bili", replacement);
            Assert.Equal(replacement, Assert.Single(updates).Payload);
            Assert.Equal(replacement, store.Load("bili"));
            Assert.Equal("auth", Assert.Single(worker.SentCommands).Op);

            worker.PendingCommand = Task.FromException(new IOException());
            await session.LogoutAccountAsync("bili");
            Assert.True(session.NoticeIsError);
            Assert.Contains("同步失败", session.NoticeText);
            Assert.False(store.IsLoggedIn("bili"));
            Assert.Equal(2, updates.Count);
            Assert.True(store.Clear("bili"));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void QrCodeRenderer_GeneratesLocalBgraBitmapWithBlackAndWhiteModules()
    {
        var url = "https://passport.bilibili.com/h5-app/passport/login/scan?navhide=1&qrcode_key=0123456789abcdef0123456789abcdef";
        var bmp = QrCodeRenderer.RenderBgra(url, targetPixelSize: 180);

        Assert.NotNull(bmp);
        Assert.Equal(bmp!.Width, bmp.Height);
        Assert.True(bmp.Width >= 100);
        Assert.Equal(bmp.Width * bmp.Height * 4, bmp.BgraPixels.Length);

        var hasBlack = false;
        var hasWhite = false;
        for (var i = 0; i < bmp.BgraPixels.Length; i += 4)
        {
            if (bmp.BgraPixels[i] == 0x00 && bmp.BgraPixels[i + 3] == 0xFF)
            {
                hasBlack = true;
            }
            else if (bmp.BgraPixels[i] == 0xFF && bmp.BgraPixels[i + 3] == 0xFF)
            {
                hasWhite = true;
            }

            if (hasBlack && hasWhite)
            {
                break;
            }
        }

        Assert.True(hasBlack && hasWhite);
    }
}
