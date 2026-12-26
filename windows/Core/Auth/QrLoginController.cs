using Livenook.Core.Abstractions;
using Livenook.Core.Protocol;

namespace Livenook.Core.Auth;

public interface IAuthWorker : IAsyncDisposable
{
    bool IsRunning { get; }

    Task StartAsync(
        string siteCode,
        Action<BridgeEvent> onEvent,
        Action onExited,
        CancellationToken cancellationToken
    );

    Task SendCommandAsync(AuthCommand command, CancellationToken cancellationToken);

    Task StopAsync(CancellationToken cancellationToken);
}

public enum QrLoginPhase
{
    Loading,
    Ready,
    Scanned,
    Expired,
    Error,
    Succeeded,
    Cancelled,
}

/// <summary>
/// Pure C# state machine for optional Bilibili / Douyu official QR login (`auth_live.py`).
/// Supports refresh, cancel, room-bound auto-cancel, and strict generation isolation.
/// </summary>
public sealed class QrLoginController : IAsyncDisposable
{
    private readonly Func<IAuthWorker?> _workerFactory;
    private readonly Action<Action> _dispatchToUi;

    private IAuthWorker? _worker;
    private long _generation;
    private bool _finished;
    private bool _disposed;

    public QrLoginController(
        string siteCode,
        string platformName,
        string targetKey,
        string targetName,
        bool boundToRoom,
        Guid? boundSessionId,
        Func<IAuthWorker?> workerFactory,
        Action<Action>? dispatchToUi = null
    )
    {
        SiteCode = siteCode;
        PlatformName = platformName;
        TargetKey = targetKey;
        TargetName = targetName;
        BoundToRoom = boundToRoom;
        BoundSessionId = boundSessionId;
        _workerFactory = workerFactory;
        _dispatchToUi = dispatchToUi ?? (action => action());
    }

    public event Action? StateChanged;

    public event Action<string>? Succeeded;

    public string SiteCode { get; }

    public string PlatformName { get; }

    public string TargetKey { get; }

    public string TargetName { get; }

    public bool BoundToRoom { get; }

    public Guid? BoundSessionId { get; }

    public QrLoginPhase Phase { get; private set; } = QrLoginPhase.Loading;

    public string QrUrl { get; private set; } = string.Empty;

    public string StatusText { get; private set; } = "正在获取二维码…";

    public bool CanRefresh { get; private set; }

    public bool ShowSpinner => Phase == QrLoginPhase.Loading;

    public bool ShowExpiredOverlay => Phase == QrLoginPhase.Expired || (Phase == QrLoginPhase.Error && !string.IsNullOrEmpty(QrUrl));

    public string SubtitleText =>
        string.IsNullOrEmpty(TargetName)
            ? "扫码登录后可解锁该平台全部画质"
            : $"扫码登录后解锁「{TargetName}」等全部画质";

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_finished || _disposed)
        {
            return;
        }

        var gen = await StopWorkerAsync(sendCancel: false, cancellationToken);
        if (!IsCurrent(gen))
        {
            return;
        }

        Phase = QrLoginPhase.Loading;
        StatusText = "正在获取二维码…";
        CanRefresh = false;
        NotifyStateChanged();

        var worker = _workerFactory();
        if (worker is null)
        {
            ShowFailure("缺少内嵌 Python 3.14 运行时，无法生成登录二维码。");
            return;
        }

        _worker = worker;

        try
        {
            await worker.StartAsync(
                SiteCode,
                ev => Dispatch(() => HandleEvent(gen, ev)),
                () => Dispatch(() => HandleExited(gen)),
                cancellationToken
            );
        }
        catch
        {
            if (IsCurrent(gen))
            {
                ShowFailure("无法启动扫码登录程序，请稍后重试。");
            }
        }
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (_finished || _disposed)
        {
            return;
        }

        Phase = QrLoginPhase.Loading;
        StatusText = "正在刷新二维码…";
        CanRefresh = false;
        NotifyStateChanged();

        var worker = _worker;
        if (worker is not null && worker.IsRunning)
        {
            try
            {
                await worker.SendCommandAsync(AuthCommand.Refresh(), cancellationToken);
                return;
            }
            catch
            {
                // Restart only if the failed command still belongs to this worker.
                if (!ReferenceEquals(_worker, worker))
                {
                    return;
                }
            }
        }

        await StartAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task CancelAsync(CancellationToken cancellationToken = default)
    {
        if (_finished)
        {
            return;
        }

        _finished = true;
        Phase = QrLoginPhase.Cancelled;
        NotifyStateChanged();
        await StopWorkerAsync(sendCancel: true, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        var sendCancel = !_finished;
        _finished = true;
        await StopWorkerAsync(sendCancel, CancellationToken.None).ConfigureAwait(false);
    }

    private bool IsCurrent(long generation) => !_finished && Volatile.Read(ref _generation) == generation;

    private void HandleEvent(long gen, BridgeEvent ev)
    {
        if (!IsCurrent(gen))
        {
            return;
        }

        switch (ev.Kind)
        {
            case "qr":
            {
                var url = ev.Get("url");
                if (string.IsNullOrWhiteSpace(url))
                {
                    ShowFailure("二维码链接无效，请点击刷新重试。");
                    return;
                }

                QrUrl = url;
                Phase = QrLoginPhase.Ready;
                var text = ev.Get("text");
                StatusText = string.IsNullOrEmpty(text) ? "请使用手机 App 扫码登录" : text;
                CanRefresh = true;
                NotifyStateChanged();
                break;
            }

            case "status":
            {
                var state = ev.Get("state");
                var text = ev.Get("text");
                if (!string.IsNullOrEmpty(text))
                {
                    StatusText = text;
                }

                if (string.Equals(state, "scanned", StringComparison.Ordinal))
                {
                    Phase = QrLoginPhase.Scanned;
                }
                else if (string.Equals(state, "expired", StringComparison.Ordinal))
                {
                    Phase = QrLoginPhase.Expired;
                    CanRefresh = true;
                }

                NotifyStateChanged();
                break;
            }

            case "error":
            {
                var text = ev.Get("text");
                ShowFailure(string.IsNullOrEmpty(text) ? "获取二维码失败，请点击刷新重试。" : text);
                break;
            }

            case "done":
            {
                var payload = ev.Get("payload");
                if (string.IsNullOrWhiteSpace(payload))
                {
                    ShowFailure("未收到有效登录凭据，请点击刷新重试。");
                    return;
                }

                _finished = true;
                Phase = QrLoginPhase.Succeeded;
                StatusText = "登录成功，正在解锁画质…";
                CanRefresh = false;
                NotifyStateChanged();
                _ = StopWorkerAsync(sendCancel: false, CancellationToken.None);
                Succeeded?.Invoke(payload);
                break;
            }
        }
    }

    private void HandleExited(long gen)
    {
        if (!IsCurrent(gen))
        {
            return;
        }

        ShowFailure("登录连接已断开，请点击刷新重试。");
    }

    private void ShowFailure(string text)
    {
        Phase = QrLoginPhase.Error;
        StatusText = text;
        CanRefresh = true;
        NotifyStateChanged();
    }

    private async Task<long> StopWorkerAsync(bool sendCancel, CancellationToken cancellationToken)
    {
        var generation = Interlocked.Increment(ref _generation);
        var worker = Interlocked.Exchange(ref _worker, null);
        if (worker is null)
        {
            return generation;
        }

        if (sendCancel && worker.IsRunning)
        {
            try
            {
                await worker.SendCommandAsync(AuthCommand.Cancel(), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // A disconnected worker cannot acknowledge cancellation. Still release it.
            }
        }

        await WorkerCleanup.StopAndDisposeAsync(worker, worker.StopAsync, cancellationToken).ConfigureAwait(false);
        return generation;
    }

    private void Dispatch(Action action)
    {
        if (!_disposed)
        {
            _dispatchToUi(action);
        }
    }

    private void NotifyStateChanged() => StateChanged?.Invoke();
}
