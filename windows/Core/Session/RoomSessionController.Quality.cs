using Livenook.Core.Protocol;

namespace Livenook.Core.Session;

public sealed record QualityMenuItem(
    string Key,
    string BaseLabel,
    string DisplayLabel,
    bool IsLocked,
    bool IsLogoutAction
);

public sealed record LockedQualityAction(
    string SiteCode,
    string PlatformName,
    string QualityKey,
    string QualityName
);

public sealed record AuthUpdateEvent(string SiteCode, string Payload);

public sealed partial class RoomSessionController
{
    public event Action<LockedQualityAction>? LockedQualityClicked;

    public event Action<string>? LogoutRequested;

    public event Action<AuthUpdateEvent>? AuthEventReceived;

    public bool IsBusy { get; private set; }

    public bool CanReload { get; private set; }

    // Quality menu state.
    public IReadOnlyList<QualityMenuItem> QualityItems { get; private set; } = Array.Empty<QualityMenuItem>();

    public string SelectedQualityKey { get; private set; } = string.Empty;

    public string SelectedQualityLabel { get; private set; } = "画质";

    public bool IsLoggedIn { get; private set; }

    public bool IsSingleQuality => QualityItems.Count == 1;

    public bool CanSelectQuality => QualityItems.Count > 1 && !IsBusy;

    public string QualityTooltip { get; private set; } = "选择直播间提供的清晰度";

    private void ResetQualityState()
    {
        QualityItems = Array.Empty<QualityMenuItem>();
        SelectedQualityKey = string.Empty;
        SelectedQualityLabel = "画质";
        IsLoggedIn = false;
        IsBusy = false;
        CanReload = false;
        UpdateQualityTooltip();
    }

    public async Task ReloadRoomAsync(CancellationToken cancellationToken = default)
    {
        if (!CanReload || !IsWorkerRunning)
        {
            return;
        }

        _recoveries = 0;
        IsBusy = true;
        CanReload = false;
        if (CanRetryChat)
        {
            SetChatStatus("正在刷新聊天…");
        }

        NotifyStateChanged();

        await SendCommandAsync(BridgeCommand.Refresh(), cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> SelectQualityAsync(string key, CancellationToken cancellationToken = default)
    {
        if (IsBusy || !IsWorkerRunning)
        {
            return false;
        }

        var item = QualityItems.FirstOrDefault(x => x.Key == key);
        if (item is null)
        {
            return false;
        }

        if (item.IsLogoutAction)
        {
            if (!string.IsNullOrEmpty(CurrentSiteCode))
            {
                LogoutRequested?.Invoke(CurrentSiteCode);
            }

            return false;
        }

        if (item.IsLocked)
        {
            var action = new LockedQualityAction(CurrentSiteCode, CurrentPlatformName, item.Key, item.BaseLabel);
            LockedQualityClicked?.Invoke(action);
            if (LockedQualityClicked is null)
            {
                SetNotice($"「{item.BaseLabel}」需登录{CurrentPlatformName}账号解锁。", isError: false);
            }

            return false;
        }

        if (item.Key == SelectedQualityKey)
        {
            return false;
        }

        _recoveries = 0;
        await SendCommandAsync(BridgeCommand.Quality(item.Key), cancellationToken).ConfigureAwait(false);
        return true;
    }

    private void HandleQualityEvent(BridgeEvent ev)
    {
        if (!ev.TryParseQuality(out var quality) || quality is null)
        {
            return;
        }

        IsBusy = quality.Busy;
        IsLoggedIn = quality.LoggedIn;

        var lockedSet = new HashSet<string>(quality.Locked, StringComparer.Ordinal);
        var items = new List<QualityMenuItem>(quality.Options.Count + 1);
        var usedNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var opt in quality.Options)
        {
            var sep = opt.Label.IndexOf(" · ", StringComparison.Ordinal);
            var baseName = sep >= 0 ? opt.Label[..sep] : opt.Label;
            var unique = usedNames.Contains(baseName) ? baseName + "（备用）" : baseName;
            usedNames.Add(unique);
            var isLocked = lockedSet.Contains(opt.Key);
            var display = isLocked ? unique + "（登录后解锁）" : unique;
            items.Add(new QualityMenuItem(opt.Key, unique, display, isLocked, IsLogoutAction: false));
        }

        if (IsLoggedIn && ProtocolContracts.SupportedAuthSites.Contains(CurrentSiteCode) && items.Count > 0)
        {
            var label = $"退出{CurrentPlatformName}登录";
            items.Add(new QualityMenuItem("__logout__", label, label, IsLocked: false, IsLogoutAction: true));
        }

        QualityItems = items;

        var selectedItem = items.FirstOrDefault(x => !x.IsLogoutAction && x.Key == quality.Selected)
            ?? items.FirstOrDefault(x => !x.IsLogoutAction && !x.IsLocked);
        SelectedQualityKey = selectedItem?.Key ?? string.Empty;
        SelectedQualityLabel = selectedItem?.BaseLabel ?? (IsBusy ? "加载中…" : "暂无画质");
        CanReload = !IsBusy;
        UpdateQualityTooltip();
        NotifyStateChanged();
    }

    private void UpdateQualityTooltip()
    {
        var res = DecodedWidth > 0 && DecodedHeight > 0 ? $"（当前解码 {DecodedWidth}×{DecodedHeight}）" : string.Empty;
        if (QualityItems.Any(x => x.IsLocked))
        {
            QualityTooltip = $"选择清晰度{res}，带「登录后解锁」的档位需登录后开放";
        }
        else if (IsSingleQuality)
        {
            QualityTooltip = $"平台当前只返回一档画质{res}";
        }
        else
        {
            QualityTooltip = $"选择直播间提供的清晰度{res}";
        }
    }

    public async Task ApplyAccountLoginAsync(
        string siteCode,
        string payloadJson,
        string wantedKey = "",
        Guid? expectedSessionId = null,
        CancellationToken cancellationToken = default
    )
    {
        if (!TryUpdateAccount(siteCode, payloadJson))
        {
            return;
        }

        var matchesSession = !expectedSessionId.HasValue || SessionId == expectedSessionId.Value;
        if (CurrentSiteCode == siteCode && matchesSession && IsWorkerRunning)
        {
            await SendCommandAsync(BridgeCommand.AuthLogin(payloadJson, wantedKey), cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var platform = RoomLink.FindByCode(siteCode)?.Name ?? siteCode;
            SetNotice($"已登录{platform}，观看该平台直播时将自动解锁全部画质。", isError: false);
        }
    }

    public async Task LogoutAccountAsync(string siteCode, CancellationToken cancellationToken = default)
    {
        if (!TryUpdateAccount(siteCode, null))
        {
            return;
        }

        var platform = RoomLink.FindByCode(siteCode)?.Name ?? siteCode;
        if (CurrentSiteCode == siteCode && IsWorkerRunning)
        {
            var sessionId = SessionId;
            var sent = await SendCommandAsync(BridgeCommand.AuthLogout(), cancellationToken);
            if (sent && SessionId == sessionId)
            {
                SetNotice($"已退出{platform}登录，正在切换回游客画质。", isError: false);
            }
        }
        else
        {
            SetNotice($"已退出{platform}登录。", isError: false);
        }
    }

    private void HandleAuthEvent(BridgeEvent ev)
    {
        var site = ev.Get("site");
        if (site == CurrentSiteCode && ev.Fields.TryGetValue("payload", out var payload))
        {
            TryUpdateAccount(site, payload.Length == 0 ? null : payload);
        }
    }

    private bool TryUpdateAccount(string siteCode, string? payload)
    {
        if (!ProtocolContracts.SupportedAuthSites.Contains(siteCode))
        {
            return false;
        }

        var saved = payload is null
            ? _accountStore?.Clear(siteCode)
            : _accountStore?.Save(siteCode, payload);
        if (saved != true)
        {
            var platform = RoomLink.FindByCode(siteCode)?.Name ?? siteCode;
            var action = payload is null ? "清除" : "保存";
            SetNotice($"无法{action}{platform}的本地登录信息，请检查文件权限或占用后重试。", isError: true);
            return false;
        }

        AuthEventReceived?.Invoke(new AuthUpdateEvent(siteCode, payload ?? string.Empty));
        return true;
    }
}
