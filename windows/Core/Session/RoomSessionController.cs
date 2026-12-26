using Livenook.Core.Abstractions;
using Livenook.Core.Chat;
using Livenook.Core.Favorites;
using Livenook.Core.Protocol;

namespace Livenook.Core.Session;

public sealed record KuaishouChoiceRequest(
    Guid SessionId,
    IReadOnlyList<KuaishouCandidate> Candidates
);

public sealed record ChatMessageItem(string Name, string Text);

/// <summary>
/// Owns the room worker and routes events on the UI thread. SelectedSite is independent of
/// CurrentSite. SessionId invalidates the previous room, MediaId invalidates its decoder callbacks.
/// </summary>
public sealed partial class RoomSessionController : IAsyncDisposable
{
    public const string AppName = "Livenook";
    public const string WelcomePrompt = "输入直播间链接或房间号开始观看";
    public const string SessionDirectoryPrefix = "livenook-live-";

    private readonly Func<IRoomWorker?> _workerFactory;
    private readonly IPlayback _playback;
    private readonly IClock _clock;
    private readonly Func<string> _createSessionDirectory;
    private readonly Action<string> _deleteSessionDirectory;
    private readonly IAccountStore? _accountStore;
    private readonly Action<Action> _dispatchToUi;

    private IRoomWorker? _activeWorker;
    private string? _activeSessionDirectory;
    private long _playSequence;
    private bool _disposed;

    public RoomSessionController(
        Func<IRoomWorker?> workerFactory,
        IPlayback playback,
        IClock clock,
        Func<string>? createSessionDirectory = null,
        Action<string>? deleteSessionDirectory = null,
        IAccountStore? accountStore = null,
        Action<Action>? dispatchToUi = null,
        int rememberedVolume = PlayerPreferences.DefaultVolume,
        bool isMuted = false
    )
    {
        _workerFactory = workerFactory;
        _playback = playback;
        _clock = clock;
        _createSessionDirectory = createSessionDirectory ?? CreateDefaultSessionDirectory;
        _deleteSessionDirectory = deleteSessionDirectory ?? DeleteSessionDirectorySafe;
        _accountStore = accountStore;
        _dispatchToUi = dispatchToUi ?? (action => action());
        RememberedVolume = Math.Clamp(rememberedVolume, 1, 100);
        IsMuted = isMuted;
    }

    public event Action? StateChanged;
    public event Action? TimelineChanged;

    public event Action<KuaishouChoiceRequest>? KuaishouChoicesRequested;

    public event Action<ChatMessageItem>? ChatMessageReceived;

    // Input state (independent from currently playing room).
    public int SelectedSite { get; private set; }

    public string InputText { get; private set; } = string.Empty;

    public string LinkErrorText { get; private set; } = string.Empty;

    public string EntryTooltip => RoomLink.GetEntryTooltip(SelectedSite);

    public RoomLink? InputLink => GetInputLink(null);

    public RoomLink? GetInputLink(RoomLibrary? favorites)
    {
        var site = SelectedSite;
        if (site < 0 || site >= RoomLink.Platforms.Count)
        {
            return null;
        }

        var text = InputText.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var typed = RoomLink.Parse(text);
        if (typed is null)
        {
            return RoomLink.ValidId(text, site) ? RoomLink.Direct(site, text) : null;
        }

        if (typed.Site != site)
        {
            return null;
        }

        if (
            string.Equals(CurrentInput, typed.Address, StringComparison.Ordinal)
            && RoomUrl is not null
            && RoomLink.Parse(RoomUrl.AbsoluteUri) is { } resolved
        )
        {
            // Keep an existing short-link entry editable under its original key.
            return favorites?.FindRoom(typed) is null ? resolved : typed;
        }

        return typed;
    }

    // Active session identity & metadata.
    public Guid SessionId { get; private set; } = Guid.NewGuid();

    public Guid MediaId { get; private set; } = Guid.NewGuid();

    public int CurrentSite { get; private set; } = -1;

    private PlatformInfo? CurrentPlatform =>
        CurrentSite >= 0 && CurrentSite < RoomLink.Platforms.Count ? RoomLink.Platforms[CurrentSite] : null;

    public string CurrentSiteCode => CurrentPlatform?.Code ?? string.Empty;

    public string CurrentPlatformName => CurrentPlatform?.Name ?? string.Empty;

    public string CurrentInput { get; private set; } = string.Empty;

    public Uri? RoomUrl { get; private set; }

    public bool CanOpenExternal => RoomUrl is not null;

    public string AuthorName { get; private set; } = string.Empty;

    public bool IsCurrentRoom(RoomLink link) =>
        link.Site == CurrentSite && (link.Address == CurrentInput || link.Address == RoomUrl?.AbsoluteUri);

    public string RoomHeading { get; private set; } = AppName;

    public bool IsWorkerRunning => _activeWorker is not null;

    // Status, notice, chat & Kuaishou picker state.
    public string NoticeText { get; private set; } = WelcomePrompt;

    public bool NoticeIsError { get; private set; }

    public string ChatPlaceholderTitle { get; private set; } = "等待连接";

    public string ChatPlaceholderHint { get; private set; } = "连接后在这里查看实时聊天。";

    public string ChatStatusText { get; private set; } = string.Empty;

    public bool CanRetryChat { get; private set; }

    public KuaishouChoiceRequest? PendingKuaishouChoices { get; private set; }

    public bool SelectSite(int site)
    {
        if (site < 0 || site >= RoomLink.Platforms.Count)
        {
            return false;
        }

        SelectedSite = site;
        LinkErrorText = string.Empty;
        NotifyStateChanged();
        return true;
    }

    public bool UpdateInputText(string? rawText)
    {
        InputText = rawText ?? string.Empty;
        LinkErrorText = string.Empty;
        var previousSite = SelectedSite;
        SelectedSite = RoomLink.DetectFullUrlSite(InputText) ?? previousSite;
        var switched = SelectedSite != previousSite;
        NotifyStateChanged();
        return switched;
    }

    public Task<bool> SubmitInputAsync(CancellationToken cancellationToken = default)
    {
        var resolution = RoomLink.ResolveInput(InputText, SelectedSite);
        if (!resolution.IsValid || resolution.Link is null)
        {
            LinkErrorText = RoomLink.GetErrorMessage(resolution.Error);
            NotifyStateChanged();
            return Task.FromResult(false);
        }

        SelectedSite = resolution.TargetSite;
        LinkErrorText = string.Empty;
        return PlayRoomAsync(resolution.Link, cancellationToken);
    }

    public async Task<bool> PlayRoomAsync(RoomLink link, CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return false;
        }

        var input = link.Address;
        SelectedSite = link.Site;
        InputText = link.Display;
        LinkErrorText = string.Empty;

        if (IsCurrentRoom(link) && IsWorkerRunning && (IsBusy || CanReload))
        {
            await ReloadRoomAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }

        var playGen = Interlocked.Increment(ref _playSequence);
        // Resume on the caller's UI context before updating session state and notifying the view.
        await StopNowInternalAsync(cancellationToken);
        if (Volatile.Read(ref _playSequence) != playGen || _disposed)
        {
            return false;
        }

        var worker = _workerFactory();
        if (worker is null)
        {
            SetNotice("缺少内嵌 Python 3.14 运行时，请检查应用安装目录。", isError: true);
            return false;
        }

        string sessionDir;
        try
        {
            sessionDir = _createSessionDirectory();
        }
        catch
        {
            await WorkerCleanup.StopAndDisposeAsync(worker, worker.StopAsync);
            if (Volatile.Read(ref _playSequence) == playGen && !_disposed)
            {
                SetNotice("无法创建临时播放目录。", isError: true);
            }
            return false;
        }

        if (Volatile.Read(ref _playSequence) != playGen || _disposed)
        {
            await WorkerCleanup.StopAndDisposeAsync(worker, worker.StopAsync);
            _deleteSessionDirectory(sessionDir);
            return false;
        }

        var sessionId = SessionId;
        var siteCode = RoomLink.Platforms[link.Site].Code;
        var storedAuth = ProtocolContracts.SupportedAuthSites.Contains(siteCode) ? _accountStore?.Load(siteCode) : null;

        _activeWorker = worker;
        _activeSessionDirectory = sessionDir;
        CurrentInput = input;
        CurrentSite = link.Site;
        NoticeText = "正在识别直播间…";
        NoticeIsError = false;
        RoomHeading = "正在连接";
        ChatPlaceholderTitle = "正在连接直播间";
        ChatPlaceholderHint = "聊天加载后会在这里显示";
        NotifyStateChanged();

        try
        {
            await worker.StartAsync(
                siteCode,
                sessionDir,
                input,
                storedAuth,
                CreateEventHandler(sessionId),
                () => Dispatch(() => OnWorkerExited(sessionId)),
                cancellationToken
            );
            return true;
        }
        catch
        {
            // Once published, the worker and directory belong to the session's stop path.
            if (SessionId == sessionId)
            {
                var stop = StopNowAsync(CancellationToken.None);
                var stoppedId = SessionId;
                await stop;
                if (SessionId == stoppedId && !_disposed)
                {
                    SetNotice("无法启动本地解析程序。", isError: true);
                }
            }

            return false;
        }
    }

    public Task StopNowAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _playSequence);
        return StopNowInternalAsync(cancellationToken);
    }

    private Task StopNowInternalAsync(CancellationToken cancellationToken)
    {
        var (worker, sessionDir) = ResetSessionStateImmediate();
        return StopResourcesAsync(worker, sessionDir, cancellationToken);
    }

    public async Task<bool> ConfirmKuaishouChoiceAsync(
        Guid requestSessionId,
        string anchorId,
        CancellationToken cancellationToken = default
    )
    {
        if (SessionId != requestSessionId)
        {
            return false;
        }

        var pending = PendingKuaishouChoices;
        if (
            pending is null
            || pending.SessionId != requestSessionId
            || !RoomLink.ValidId(anchorId, 4)
            || !pending.Candidates.Any(c => string.Equals(c.AnchorId, anchorId, StringComparison.Ordinal))
        )
        {
            return false;
        }

        PendingKuaishouChoices = null;
        var link = RoomLink.Direct(4, anchorId);
        CurrentInput = link.Address;
        InputText = anchorId;
        NotifyStateChanged();

        await SendCommandAsync(BridgeCommand.ChooseKuaishou(anchorId), cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task CancelKuaishouChoiceAsync(
        Guid requestSessionId,
        CancellationToken cancellationToken = default
    )
    {
        if (SessionId != requestSessionId)
        {
            return;
        }

        PendingKuaishouChoices = null;
        await StopNowAsync(cancellationToken).ConfigureAwait(false);
    }

    private void SetChatStatus(string text, bool suggestRetry = false)
    {
        ChatStatusText = text;
        ChatPlaceholderTitle = text.Length == 0 ? "等待第一条消息" : text;
        ChatPlaceholderHint = suggestRetry
            ? "点「重连聊天」重试，不影响视频播放。"
            : "聊天内容会自动滚动。";
    }

    public async Task RetryChatAsync(CancellationToken cancellationToken = default)
    {
        if (!CanRetryChat || !IsWorkerRunning)
        {
            return;
        }

        SetChatStatus("正在重连聊天…");
        NotifyStateChanged();
        await SendCommandAsync(BridgeCommand.Chat(), cancellationToken).ConfigureAwait(false);
    }

    public void SetNotice(string text, bool isError = false)
    {
        NoticeText = text;
        NoticeIsError = isError;
        NotifyStateChanged();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopNowAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private (IRoomWorker? Worker, string? SessionDirectory) ResetSessionStateImmediate()
    {
        SessionId = Guid.NewGuid();
        MediaId = Guid.NewGuid();

        var oldWorker = _activeWorker;
        var oldDir = _activeSessionDirectory;
        _activeWorker = null;
        _activeSessionDirectory = null;

        CurrentSite = -1;
        CurrentInput = string.Empty;
        RoomUrl = null;
        AuthorName = string.Empty;
        RoomHeading = AppName;
        // Clear decoder dimensions before rebuilding the quality tooltip.
        ResetPlaybackState();
        ResetQualityState();

        PendingKuaishouChoices = null;
        ChatPlaceholderTitle = "等待连接";
        ChatPlaceholderHint = "连接后在这里查看实时聊天。";
        ChatStatusText = string.Empty;
        CanRetryChat = false;
        NoticeText = WelcomePrompt;
        NoticeIsError = false;

        NotifyStateChanged();
        return (oldWorker, oldDir);
    }

    private async Task StopResourcesAsync(
        IRoomWorker? worker,
        string? sessionDir,
        CancellationToken cancellationToken
    )
    {
        var stopWorker = worker is null
            ? Task.CompletedTask
            : WorkerCleanup.StopAndDisposeAsync(worker, worker.StopAsync);
        try
        {
            await _playback.StopAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // The worker and cache directory must be released even if VLC cannot stop.
        }

        await stopWorker.ConfigureAwait(false);

        if (!string.IsNullOrEmpty(sessionDir))
        {
            _deleteSessionDirectory(sessionDir);
        }
    }

    private async Task<bool> SendCommandAsync(BridgeCommand command, CancellationToken cancellationToken)
    {
        var worker = _activeWorker;
        if (worker is null)
        {
            return false;
        }

        try
        {
            await worker.SendCommandAsync(command, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch
        {
            Dispatch(() =>
            {
                if (ReferenceEquals(_activeWorker, worker))
                {
                    if (command.Op == "refresh" && command.Value.Length == 0)
                    {
                        IsBusy = false;
                        CanReload = true;
                        if (CanRetryChat)
                        {
                            SetChatStatus("聊天刷新失败", suggestRetry: true);
                        }
                    }
                    else if (command.Op == "chat")
                    {
                        SetChatStatus("聊天重连失败", suggestRetry: true);
                    }

                    var message = command.Op == "auth"
                        ? "本地登录状态已更新，当前房间同步失败，请重新播放。"
                        : "连接已断开，请重新播放。";
                    SetNotice(message, isError: true);
                }
            });
            return false;
        }
    }

    private void OnWorkerExited(Guid sessionId)
    {
        if (SessionId != sessionId)
        {
            return;
        }

        EndFailedSession("本地解析已退出，请重试。", showLinkError: false);
    }

    private void EndFailedSession(string message, bool showLinkError)
    {
        var (worker, dir) = ResetSessionStateImmediate();
        if (showLinkError)
        {
            LinkErrorText = message;
        }

        SetNotice(message, isError: true);
        _ = StopResourcesAsync(worker, dir, CancellationToken.None);
    }

    private Action<BridgeEvent> CreateEventHandler(Guid sessionId)
    {
        // One bounded inbox per worker. A late chat burst cannot evict the new room's events.
        var pending = new Queue<BridgeEvent>();
        void Drain()
        {
            BridgeEvent[] messages;
            lock (pending)
            {
                messages = pending.ToArray();
                pending.Clear();
            }
            foreach (var message in messages)
            {
                HandleEventCore(sessionId, message);
            }
        }

        return ev =>
        {
            // Preserve the order of disconnects and resumed messages within a burst.
            if (ev.Kind is not ("msg" or "chatStatus" or "chatError"))
            {
                Dispatch(() => HandleEventCore(sessionId, ev));
                return;
            }
            lock (pending)
            {
                if (pending.Count == ChatBuffer.ReadingBufferLimit)
                {
                    pending.Dequeue();
                }
                pending.Enqueue(ev);
                if (pending.Count > 1)
                {
                    return;
                }
            }
            Dispatch(Drain);
        };
    }

    private void HandleEventCore(Guid sessionId, BridgeEvent ev)
    {
        if (SessionId != sessionId || _disposed)
        {
            return;
        }

        var text = ev.Get("text");
        switch (ev.Kind)
        {
            case "room":
                HandleRoomEvent(ev);
                break;
            case "info":
                HandleInfoEvent(ev);
                break;
            case "chooseKS":
                if (
                    CurrentSite == 4
                    && CurrentInput == RoomLink.KuaishouHome
                    && ev.TryParseKuaishouChoices(out var candidates)
                )
                {
                    var request = new KuaishouChoiceRequest(sessionId, candidates);
                    PendingKuaishouChoices = request;
                    NotifyStateChanged();
                    KuaishouChoicesRequested?.Invoke(request);
                }
                break;
            case "media":
                HandleMediaEvent(sessionId, ev);
                break;
            case "raw":
                HandleRawEvent();
                break;
            case "time":
                HandleTimelineEvent(ev);
                break;
            case "quality":
                HandleQualityEvent(ev);
                break;
            case "auth":
                HandleAuthEvent(ev);
                break;
            case "status":
                if (text != "已连接")
                {
                    SetNotice(text);
                }
                break;
            case "error":
                if (!IsActiveMedia && !IsAwaitingFirstFrame && InputLink?.Address == CurrentInput)
                {
                    LinkErrorText = text;
                }

                SetNotice(text, isError: true);
                break;
            case "invalid":
                var stillSelected = InputLink?.Address == CurrentInput
                    || (CurrentInput == RoomLink.KuaishouHome && SelectedSite == 4);
                EndFailedSession(text, stillSelected);
                break;
            case "chatStatus":
            case "chatError":
                var status = ev.Kind == "chatError" ? "聊天连接已断开" : text;
                SetChatStatus(status, suggestRetry: status.Length > 0);
                NotifyStateChanged();
                break;
            case "msg":
                if (ChatStatusText.Length > 0 && !string.IsNullOrWhiteSpace(text))
                {
                    SetChatStatus(string.Empty);
                    NotifyStateChanged();
                }
                var sender = ev.Get("name");
                ChatMessageReceived?.Invoke(new ChatMessageItem(string.IsNullOrEmpty(sender) ? "观众" : sender, text));
                break;
        }
    }

    private void HandleRoomEvent(BridgeEvent ev)
    {
        if (!ev.TryValidateRoom(CurrentSite, out var canonicalUrl))
        {
            return;
        }

        RoomHeading = CurrentPlatformName + "直播";
        RoomUrl = canonicalUrl ?? RoomUrl;

        if (RoomUrl is not null || CurrentSite == 0)
        {
            CanRetryChat = true;
            SetChatStatus("正在连接聊天…");
        }
        else
        {
            CanRetryChat = false;
            ChatStatusText = string.Empty;
            ChatPlaceholderTitle = "此分享链接缺少网页房间号";
            ChatPlaceholderHint = "请使用电脑端直播间网址。";
        }

        NotifyStateChanged();
    }

    private void HandleInfoEvent(BridgeEvent ev)
    {
        var author = ev.Get("name").Trim();
        var topic = ev.Get("title");
        if (author.Length == 0 && topic.Length == 0)
        {
            return;
        }

        // A quality refresh can return only the title. The author is reset on room change.
        if (author.Length > 0)
        {
            AuthorName = author;
        }

        RoomHeading = AuthorName.Length == 0 ? topic
            : topic.Length == 0 || topic == AuthorName ? AuthorName
            : $"{AuthorName}  ·  {topic}";

        NotifyStateChanged();
    }

    private void Dispatch(Action action)
    {
        if (_disposed)
        {
            return;
        }

        _dispatchToUi(action);
    }

    private void NotifyStateChanged() => StateChanged?.Invoke();

    public static int CleanupStaleSessionDirectories(string? baseTempDirectory = null)
    {
        var root = string.IsNullOrWhiteSpace(baseTempDirectory) ? Path.GetTempPath() : baseTempDirectory;
        if (!Directory.Exists(root))
        {
            return 0;
        }

        var removed = 0;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(root, SessionDirectoryPrefix + "*"))
            {
                try
                {
                    Directory.Delete(dir, recursive: true);
                    removed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Skip directories still locked by another active Livenook session.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore transient temp-root access errors during best-effort startup cleanup.
        }

        return removed;
    }

    private static string CreateDefaultSessionDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), SessionDirectoryPrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteSessionDirectorySafe(string dir)
    {
        if (string.IsNullOrEmpty(dir))
        {
            return;
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }

                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt < 2)
                {
                    Thread.Sleep(30);
                }
            }
        }
    }
}
