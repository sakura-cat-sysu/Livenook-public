using LibVLCSharp.Platforms.Windows;
using Livenook.Core;
using Livenook.Core.Chat;
using Livenook.Core.Danmaku;
using Livenook.Core.Favorites;
using Livenook.Core.Session;
using Livenook.Platform;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI;

namespace Livenook.App;

public sealed partial class MainWindow : Window
{
    private static readonly SolidColorBrush AccentBrush = (SolidColorBrush)Application.Current.Resources["PlayerAccent"];
    private static readonly Style ActionStyle = (Style)Application.Current.Resources["ActionButton"];
    private static readonly SolidColorBrush HairlineBrush = (SolidColorBrush)Application.Current.Resources["Hairline"];
    private static readonly SolidColorBrush TextBrush = (SolidColorBrush)Application.Current.Resources["PlayerText"];
    private static readonly SolidColorBrush ErrorBrush = new(Color.FromArgb(0xFF, 0xFF, 0x9E, 0x64));
    private static readonly SolidColorBrush CheckingBrush = new(Color.FromArgb(0xFF, 0x6C, 0xB8, 0xFF));
    private static readonly SolidColorBrush StarGoldBrush = new(Color.FromArgb(0xFF, 0xFF, 0xD8, 0x6B));
    private static readonly SolidColorBrush MutedDotBrush = new(Color.FromArgb(0x52, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush DimTextBrush = (SolidColorBrush)Application.Current.Resources["MutedText"];
    private static readonly SolidColorBrush ChatSelectionBrush = (SolidColorBrush)Application.Current.Resources["AccentButtonBackground"];
    private static readonly SolidColorBrush ChatTextBrush = new(Color.FromArgb(0xEC, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush WhiteBrush = new(Colors.White);
    private static readonly SolidColorBrush BulletStrokeBrush = new(Color.FromArgb(0xEB, 0x00, 0x00, 0x00));

    private static readonly SolidColorBrush[] SenderBrushes =
    [
        new(Color.FromArgb(0xFF, 0xC8, 0xCF, 0xF3)),
        new(Color.FromArgb(0xFF, 0x8A, 0xC4, 0xFF)),
        new(Color.FromArgb(0xFF, 0xFF, 0xB8, 0x7A)),
        new(Color.FromArgb(0xFF, 0xFF, 0x9A, 0xC8)),
        new(Color.FromArgb(0xFF, 0xA8, 0xA4, 0xFF)),
        new(Color.FromArgb(0xFF, 0x7A, 0xE5, 0xF5)),
        new(Color.FromArgb(0xFF, 0xD2, 0x9E, 0xFF)),
    ];

    private readonly VlcPlayback _playback = new();
    private readonly SystemClock _clock = new();
    private readonly RoomLibrary _library = new();
    private readonly DpapiAccountStore _accountStore = new();
    private readonly StatusChecksController _statusChecks;
    private readonly RoomSessionController _session;
    private readonly PythonRuntimePaths? _pythonRuntime;
    private readonly ChatBuffer _chatBuffer = new();
    private readonly DanmakuConfigStore _danmakuStore = new();
    private readonly DanmakuScheduler _danmaku;

    private readonly DispatcherTimer _decoderPollTimer = new();
    private readonly DispatcherTimer _toastTimer = new();
    private readonly DispatcherTimer _chatFlushTimer = new();
    private readonly DispatcherTimer _hudIdleTimer = new();
    private readonly DispatcherTimer _preferencesTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };

    private (string Text, bool IsError, bool AwaitingFrame)? _lastToast;
    private IReadOnlyList<QualityMenuItem>? _renderedQualityItems;
    private bool _toastDismissed;
    private bool? _liveHighlighted;
    private SolidColorBrush? _roomFieldStroke;
    private bool _syncingUi = true;
    private bool _closing;

    public MainWindow()
    {
        RoomSessionController.CleanupStaleSessionDirectories();

        _pythonRuntime = PythonRuntimeLocator.TryLocate();
        _danmaku = new DanmakuScheduler(_danmakuStore.Config);
        _statusChecks = new StatusChecksController(
            workerFactory: CreateStatusWorker,
            clock: _clock,
            dispatchToUi: DispatchToUi
        );
        _statusChecks.Changed += () => RenderFavoritesFlyout(reset: false);

        _session = new RoomSessionController(
            workerFactory: CreateRoomWorker,
            playback: _playback,
            clock: _clock,
            accountStore: _accountStore,
            dispatchToUi: DispatchToUi,
            rememberedVolume: _preferences.RememberedVolume,
            isMuted: _preferences.IsMuted
        );

        _session.StateChanged += OnSessionStateChanged;
        _session.TimelineChanged += OnTimelineChanged;
        _session.KuaishouChoicesRequested += OnKuaishouChoicesRequested;
        _session.ChatMessageReceived += OnChatMessageReceived;
        _session.LockedQualityClicked += OnLockedQualityClicked;
        _session.LogoutRequested += OnLogoutRequested;
        _session.AuthEventReceived += OnAuthEventReceived;

        InitializeComponent();
        Title = RoomSessionController.AppName;
        _preferencesTimer.Tick += (_, _) => SavePreferences();
        InitializeAppWindow();
        InitializeControls();
        _syncingUi = false;

        _decoderPollTimer.Interval = TimeSpan.FromMilliseconds(600);
        _decoderPollTimer.Tick += OnDecoderPollTick;
        _decoderPollTimer.Start();

        _toastTimer.Tick += OnToastTimerTick;

        _chatFlushTimer.Interval = TimeSpan.FromMilliseconds(ChatBuffer.BatchFlushIntervalMs);
        _chatFlushTimer.Tick += OnChatFlushTick;

        _hudIdleTimer.Interval = TimeSpan.FromSeconds(2.5);
        _hudIdleTimer.Tick += OnHudIdleTick;
        InitializeMotion();

        RootGrid.GotFocus += OnHudFocusChanged;
        RootGrid.LostFocus += OnHudFocusChanged;
        foreach (var slider in new[] { VolumeSlider, MiniVolumeSlider })
        {
            slider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnDockPointerPressed), true);
            slider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnDockPointerReleased), true);
            slider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnDockPointerReleased), true);
            slider.PointerCanceled += OnDockPointerReleased;
        }

        TimelineSlider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnTimelinePointerPressed), true);
        TimelineSlider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnTimelinePointerReleased), true);
        TimelineSlider.PointerCaptureLost += OnTimelinePointerReleased;
        TimelineSlider.ValueChanged += OnTimelineSliderValueChanged;

        Activated += OnWindowActivated;
        Closed += OnWindowClosed;

        SyncDanmakuUiFromConfig();
        SyncAccountMenus();
        SyncFavoritesToolbar();
        SyncViewFromSession();
    }

    private PythonRuntimePaths? ResolvePythonRuntime() => _pythonRuntime ?? PythonRuntimeLocator.TryLocate();

    private PythonRoomWorker? CreateRoomWorker() =>
        ResolvePythonRuntime() is { } runtime ? new PythonRoomWorker(runtime) : null;

    private PythonStatusCheckerWorker? CreateStatusWorker() =>
        ResolvePythonRuntime() is { } runtime ? new PythonStatusCheckerWorker(runtime) : null;

    private PythonAuthWorker? CreateAuthWorker() =>
        ResolvePythonRuntime() is { } runtime ? new PythonAuthWorker(runtime) : null;

    private void InitializeControls()
    {
        foreach (var platform in RoomLink.Platforms)
        {
            SitePicker.Items.Add(platform.Name);
        }

        SitePicker.SelectedIndex = _session.SelectedSite;
        VolumeSlider.Value = MiniVolumeSlider.Value = MoreVolumeSlider.Value = _session.Volume;

        AddSegments<DanmakuArea>(
            DanmakuAreaPicker, area => area.ToTitle(), (cfg, area) => cfg with { Area = area });
        AddSegments<DanmakuSpeed>(
            DanmakuSpeedPicker, speed => speed.ToTitle(), (cfg, speed) => cfg with { Speed = speed });
        AddSegments<DanmakuDensity>(
            DanmakuDensityPicker, density => density.ToTitle(), (cfg, density) => cfg with { Density = density });
    }

    private void AddSegments<T>(Grid group, Func<T, string> title, Func<DanmakuConfig, T, DanmakuConfig> select)
        where T : struct, Enum
    {
        var indicator = new Border
        {
            Background = (SolidColorBrush)Application.Current.Resources["AccentButtonBackground"],
            CornerRadius = new CornerRadius(8),
            IsHitTestVisible = false,
        };
        Canvas.SetZIndex(indicator, -1);

        void PlaceIndicator(RadioButton selected, bool animate)
        {
            var x = selected.ActualOffset.X - group.Children[0].ActualOffset.X;
            Motion.Move(indicator, new(x, 0, 0), animate ? 180 : 0);
        }

        foreach (var value in Enum.GetValues<T>())
        {
            var option = new RadioButton { Content = title(value), GroupName = group.Name };
            option.Checked += (_, _) =>
            {
                PlaceIndicator(option, group.IsLoaded);
                if (!_syncingUi)
                {
                    ApplyDanmakuConfig(select(_danmakuStore.Config, value));
                }
            };

            Grid.SetColumn(option, group.ColumnDefinitions.Count);
            group.ColumnDefinitions.Add(new ColumnDefinition());
            group.Children.Add(option);
        }

        // Keep the indicator under the buttons without changing their enum indices or focus order.
        group.Children.Add(indicator);
        group.SizeChanged += (_, _) =>
        {
            if (group.Children.OfType<RadioButton>().FirstOrDefault(option => option.IsChecked == true) is { } selected)
            {
                PlaceIndicator(selected, false);
            }
        };
    }

    private void DispatchToUi(Action action)
    {
        if (_closing)
        {
            return;
        }

        if (DispatcherQueue.HasThreadAccess)
        {
            action();
        }
        else
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_closing)
                {
                    action();
                }
            });
        }
    }

    private void OnVideoViewInitialized(object? sender, InitializedEventArgs e)
    {
        try
        {
            var player = _playback.Initialize(e.SwapChainOptions);
            VideoStage.MediaPlayer = player;
            _ = _playback.SetSoundAsync(_session.Volume, _session.IsMuted);
        }
        catch (Exception ex)
        {
            _session.SetNotice("播放引擎初始化失败：" + ex.Message, isError: true);
        }
    }

    private async void OnDecoderPollTick(object? sender, object e)
    {
        if (_closing)
        {
            return;
        }

        await _session.PollDecoderAsync();
    }

    private void OnSessionStateChanged()
    {
        if (_preferences.RememberedVolume != _session.RememberedVolume || _preferences.IsMuted != _session.IsMuted)
        {
            UpdatePreferences(_preferences with { RememberedVolume = _session.RememberedVolume, IsMuted = _session.IsMuted });
        }

        if (_activeKuaishouDialog is not null && _activeKuaishouSessionId != _session.SessionId)
        {
            DismissDialogSafe(_activeKuaishouDialog);
        }

        if (_activeQrLogin is { BoundToRoom: true } boundQr && boundQr.BoundSessionId != _session.SessionId)
        {
            _ = CancelActiveQrLoginAsync();
        }

        if (!_session.IsWorkerRunning)
        {
            ResetChatView();
            RecycleDanmakuIds(_danmaku.Clear(resetFilter: true));
        }

        _danmaku.SetPaused(_session.IsPaused);
        RecycleDanmakuIds(_danmaku.SetReplayHidden(_session.IsReplayMode));
        SyncDanmakuVisibility();
        SyncDanmakuLoop();

        SyncFavoritesToolbar();
        SyncViewFromSession();
    }

    private void SyncViewFromSession()
    {
        var wasSyncing = _syncingUi;
        _syncingUi = true;
        try
        {
            SyncRoomInput();
            SyncPlaybackControls();
            SyncQualityMenu();
            SyncSoundControls();
            SyncChatStatus();
        }
        finally
        {
            _syncingUi = wasSyncing;
        }
    }

    private void SyncRoomInput()
    {
        RoomHeader.Visibility = _session.IsWorkerRunning || _session.IsVideoVisible
            ? Visibility.Visible : Visibility.Collapsed;
        RoomHeadingText.Text = _windowMode == AppWindowMode.Mini && !string.IsNullOrEmpty(_session.AuthorName)
            ? _session.AuthorName
            : _session.RoomHeading;
        ToolTipService.SetToolTip(RoomHeadingText, _session.RoomHeading);

        if (SitePicker.SelectedIndex != _session.SelectedSite)
        {
            SitePicker.SelectedIndex = _session.SelectedSite;
        }

        if (!string.Equals(RoomInputBox.Text, _session.InputText, StringComparison.Ordinal))
        {
            RoomInputBox.Text = _session.InputText;
            RoomInputBox.SelectionStart = RoomInputBox.Text.Length;
        }

        ToolTipService.SetToolTip(RoomInputBox, _session.EntryTooltip);

        var hasError = !string.IsNullOrEmpty(_session.LinkErrorText);
        if (hasError)
        {
            LinkErrorText.Text = _session.LinkErrorText;
        }

        ShowSurface(LinkErrorText, hasError, y: -3);
        UpdateRoomFieldBorder();
    }

    private void OnTimelineChanged()
    {
        var wasSyncing = _syncingUi;
        _syncingUi = true;
        try
        {
            SyncTimelineControls();
        }
        finally
        {
            _syncingUi = wasSyncing;
        }
    }

    private void SyncPlaybackControls()
    {
        WelcomeOverlay.IsHitTestVisible = _session.IsWelcomeVisible;
        ShowSurface(WelcomeOverlay, _session.IsWelcomeVisible, 160, 160);
        if (_session.IsWelcomeVisible)
        {
            WelcomeSubtitle.Text = string.IsNullOrEmpty(_session.NoticeText)
                ? RoomSessionController.WelcomePrompt
                : _session.NoticeText;
        }

        SyncToastState();
        SyncTimelineControls();
        SyncPlaybackActions();
    }

    private void SyncTimelineControls()
    {
        LiveDot.Fill = _session.IsLiveDotPulsing ? AccentBrush : MutedDotBrush;
        SyncLivePulse();

        PositionText.Text = _session.PositionText;
        var atLiveEdge = !_session.IsPaused && !_session.TimelineEnded && _session.FollowingLive
            && (_session.IsActiveMedia || _session.IsDirectPlayback);
        PositionText.Foreground = atLiveEdge ? AccentBrush : DimTextBrush;
        HistoryText.Text = _session.HistoryText;
        MoreHistoryText.Text = $"{_session.PositionText} · {_session.HistoryText}";
        ToolTipService.SetToolTip(PositionText, MoreHistoryText.Text);
        ToolTipService.SetToolTip(TimelineSlider, $"向左拖动回看 · {_session.HistoryText}");

        TimelineSlider.IsEnabled = _session.CanSeek;
        if (!_session.IsDraggingTimeline && Math.Abs(TimelineSlider.Value - _session.TimelineFraction) > 0.0005)
        {
            TimelineSlider.Value = _session.TimelineFraction;
        }

        LiveButton.IsEnabled = MoreLiveButton.IsEnabled = _session.CanReturnToLive;
        LiveButton.Content = MoreLiveButton.Content = _session.LiveButtonText;
        if (_liveHighlighted != _session.IsLiveButtonHighlighted)
        {
            _liveHighlighted = _session.IsLiveButtonHighlighted;
            var fill = _liveHighlighted.Value ? "AccentButtonBackground" : "ButtonBackground";
            LiveButton.Background = (SolidColorBrush)Application.Current.Resources[fill];
            LiveButton.Foreground = Motion.Tint(LiveButton.Foreground, _liveHighlighted.Value ? WhiteBrush : TextBrush);
        }

        PauseButton.IsEnabled = MiniPauseButton.IsEnabled = _session.CanPause;
    }

    private void SyncPlaybackActions()
    {
        var pauseGlyph = _session.IsPaused ? "\uE768" : "\uE769";
        SyncGlyph(PauseIcon, pauseGlyph);
        SyncGlyph(MiniPauseIcon, pauseGlyph);
        var pauseAction = _session.IsPaused ? "继续播放" : "暂停播放";
        AutomationProperties.SetName(PauseButton, pauseAction);
        AutomationProperties.SetName(MiniPauseButton, pauseAction);
        ToolTipService.SetToolTip(PauseButton, $"{pauseAction}（Space）");
        ToolTipService.SetToolTip(MiniPauseButton, pauseAction);

        ReloadButton.IsEnabled = MiniReloadButton.IsEnabled = MoreReloadButton.IsEnabled = _session.CanReload;
        UpdateDockLayout();
        UpdateNormalHud();
    }

    private void SyncQualityMenu()
    {
        var hasRes = _session.DecodedWidth > 0 && _session.DecodedHeight > 0;
        WindowResolution.Text = hasRes ? $"{_session.DecodedWidth}×{_session.DecodedHeight}" : string.Empty;
        QualityButtonText.Text = _session.SelectedQualityLabel;
        QualityButton.IsEnabled = _session.CanSelectQuality;
        QualityButton.Visibility = _session.QualityItems.Count > 0 || _session.IsBusy
            ? Visibility.Visible : Visibility.Collapsed;
        QualityChevron.Visibility = _session.CanSelectQuality ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(QualityButton, $"画质，{_session.SelectedQualityLabel}");
        ToolTipService.SetToolTip(QualityButton, $"{_session.SelectedQualityLabel} · {_session.QualityTooltip}");
        // Selection and labels are replaced together on quality events and session reset.
        if (!ReferenceEquals(_renderedQualityItems, _session.QualityItems))
        {
            RebuildQualityFlyout();
            _renderedQualityItems = _session.QualityItems;
        }
    }

    private void SyncSoundControls()
    {
        var muteGlyph = _session.IsMuted ? "\uE74F" : "\uE767";
        SyncGlyph(MuteIcon, muteGlyph);
        SyncGlyph(MiniMuteIcon, muteGlyph);
        var soundAction = _session.IsMuted ? "取消静音" : "静音";
        AutomationProperties.SetName(MuteButton, soundAction);
        AutomationProperties.SetName(MiniMuteButton, soundAction);
        ToolTipService.SetToolTip(MuteButton, $"{soundAction}（M）");
        ToolTipService.SetToolTip(MiniMuteButton, soundAction);
        SyncVolumeSlider(VolumeSlider);
        SyncVolumeSlider(MiniVolumeSlider);
        SyncVolumeSlider(MoreVolumeSlider);
    }

    private void SyncVolumeSlider(Slider slider)
    {
        if (Math.Abs(slider.Value - _session.Volume) > 0.5)
        {
            slider.Value = _session.Volume;
        }
    }

    private void SyncToastState()
    {
        var notice = (_session.NoticeText, _session.NoticeIsError, _session.IsAwaitingFirstFrame);
        if (_lastToast != notice)
        {
            _lastToast = notice;
            _toastDismissed = false;
            _toastTimer.Stop();
            if (!_session.IsWelcomeVisible && !string.IsNullOrEmpty(_session.NoticeText))
            {
                var seconds = _session.IsAwaitingFirstFrame ? 8.0 : (_session.NoticeIsError ? 3.8 : 2.2);
                _toastTimer.Interval = TimeSpan.FromSeconds(seconds);
                _toastTimer.Start();
            }
        }

        var showToast = !_session.IsWelcomeVisible && !string.IsNullOrEmpty(_session.NoticeText) && !_toastDismissed;
        if (showToast)
        {
            ToastText.Text = _session.NoticeText;
            ToastDot.Fill = _session.NoticeIsError ? ErrorBrush : AccentBrush;
        }

        ShowSurface(StageToast, showToast, 140, 180, y: -6, instant: _session.IsWelcomeVisible);
    }

    private void RebuildQualityFlyout()
    {
        QualityMenu.Items.Clear();
        foreach (var item in _session.QualityItems)
        {
            if (item.IsLogoutAction && QualityMenu.Items.Count > 0)
            {
                QualityMenu.Items.Add(new MenuFlyoutSeparator());
            }

            var isSelected = !item.IsLogoutAction
                && !item.IsLocked
                && string.Equals(item.Key, _session.SelectedQualityKey, StringComparison.Ordinal);

            var menuItem = new MenuFlyoutItem
            {
                Text = item.DisplayLabel,
                Tag = item.Key,
            };
            if (isSelected || item.IsLocked || item.IsLogoutAction)
            {
                menuItem.Foreground = isSelected ? AccentBrush : DimTextBrush;
                menuItem.Icon = item.IsLogoutAction
                    ? CreateLogoutIcon()
                    : new FontIcon { Glyph = isSelected ? "\uE73E" : "\uE72E", FontSize = 14 };
                if (isSelected)
                {
                    AutomationProperties.SetName(menuItem, $"已选中 {item.DisplayLabel}");
                }
            }

            menuItem.Click += OnQualityMenuItemClick;
            QualityMenu.Items.Add(menuItem);
        }
    }

    private async void OnQualityMenuItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: string key })
        {
            await _session.SelectQualityAsync(key);
        }
    }

    private void OnSitePickerChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi || SitePicker.SelectedIndex < 0)
        {
            return;
        }

        _session.SelectSite(SitePicker.SelectedIndex);
    }

    private void OnPasteLinkClick(object sender, RoutedEventArgs e)
    {
        RoomInputBox.Focus(FocusState.Programmatic);
        if (RoomInputBox.CanPasteClipboardContent)
        {
            RoomInputBox.SelectAll();
            RoomInputBox.PasteFromClipboard();
        }
    }

    private void OnRoomInputFocusChanged(object sender, RoutedEventArgs e) => UpdateRoomFieldBorder();

    private void UpdateRoomFieldBorder()
    {
        var target = !string.IsNullOrEmpty(_session.LinkErrorText) ? ErrorBrush
            : RoomInputBox.FocusState == FocusState.Unfocused ? HairlineBrush : AccentBrush;
        if (_roomFieldStroke != target)
        {
            _roomFieldStroke = target;
            RoomField.BorderBrush = Motion.Tint(RoomField.BorderBrush, target);
        }
    }

    private void OnRoomInputTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingUi)
        {
            return;
        }

        _session.UpdateInputText(RoomInputBox.Text);
    }

    private async void OnRoomInputKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            await SubmitRoomAsync();
        }
    }

    private async void OnPlayClick(object sender, RoutedEventArgs e) => await SubmitRoomAsync();

    private async Task SubmitRoomAsync()
    {
        var ok = await _session.SubmitInputAsync();
        if (!ok)
        {
            FocusRoomInput();
        }
    }

    private void EnsureRoomInputVisible()
    {
        if (_windowMode == AppWindowMode.Mini)
        {
            SetWindowMode(AppWindowMode.Normal, announce: false);
        }

        if (_sidebarHidden)
        {
            SetSidebarHidden(false, instant: true);
        }
    }

    private void FocusRoomInput()
    {
        EnsureRoomInputVisible();
        RoomInputBox.Focus(FocusState.Programmatic);
        RoomInputBox.SelectAll();
    }

    private async void OnWelcomePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_windowMode == AppWindowMode.Mini)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(RoomInputBox.Text))
        {
            FocusRoomInput();
        }
        else if (!_session.IsBusy)
        {
            await SubmitRoomAsync();
        }
    }

    private async void OnPauseClick(object sender, RoutedEventArgs e) => await _session.TogglePauseAsync();

    private async void OnLiveButtonClick(object sender, RoutedEventArgs e)
    {
        MoreFlyout.Hide();
        await _session.ReturnToLiveAsync();
    }

    private void OnTimelinePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (TimelineSlider.IsEnabled)
        {
            _session.BeginTimelineDrag();
        }
    }

    private async void OnTimelineSliderValueChanged(
        object sender,
        Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e
    )
    {
        if (_syncingUi || !TimelineSlider.IsEnabled)
        {
            return;
        }

        if (_session.IsDraggingTimeline)
        {
            _session.PreviewTimelineDrag(e.NewValue);
        }
        else
        {
            await _session.CommitTimelineDragAsync(e.NewValue);
        }
    }

    private async void OnTimelinePointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_session.IsDraggingTimeline)
        {
            await _session.CommitTimelineDragAsync(TimelineSlider.Value);
            ResetHudIdleTimerIfNeeded();
        }
    }

    private void OnToastTimerTick(object? sender, object e)
    {
        _toastTimer.Stop();
        _toastDismissed = true;
        ShowSurface(StageToast, false, exit: 180, y: -6);
    }

    private async void OnRootPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_closing || HasActiveModalDialog)
        {
            return;
        }

        static bool IsKeyDown(VirtualKey key) =>
            InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        var ctrlDown = IsKeyDown(VirtualKey.Control);
        var shiftDown = IsKeyDown(VirtualKey.Shift);
        var altDown = IsKeyDown(VirtualKey.Menu);

        // Global chord shortcuts (safe even when sidebar controls have focus).
        if (ctrlDown && !altDown)
        {
            switch (e.Key)
            {
                case VirtualKey.P when shiftDown:
                    e.Handled = true;
                    ToggleWindowMode(AppWindowMode.Mini);
                    return;
                case VirtualKey.D when shiftDown:
                    e.Handled = true;
                    ToggleDanmaku();
                    return;
                case VirtualKey.L when !shiftDown:
                    e.Handled = true;
                    FocusRoomInput();
                    return;
                case VirtualKey.D:
                    e.Handled = true;
                    await PromptFavoriteCurrentInputAsync();
                    return;
                case VirtualKey.R when !shiftDown:
                    e.Handled = true;
                    await ReloadWithFeedbackAsync();
                    return;
                case VirtualKey.B when !shiftDown:
                    e.Handled = true;
                    ToggleSidebar();
                    return;
                case (VirtualKey)221 when !shiftDown: // Ctrl+] (VK_OEM_6)
                    e.Handled = true;
                    await _session.ReturnToLiveAsync();
                    return;
            }
        }

        if (e.Key == VirtualKey.F11 && !ctrlDown && !altDown)
        {
            e.Handled = true;
            ToggleWindowMode(AppWindowMode.Fullscreen);
            return;
        }

        // Leave Escape and navigation keys to the open flyout and its controls.
        if (IsDockFlyoutOpen)
        {
            return;
        }

        if (e.Key == VirtualKey.Tab)
        {
            SetCursorHidden(false);
            SetHudVisible(true, instant: true);
            return;
        }

        if (e.Key == VirtualKey.Escape && !ctrlDown && !altDown)
        {
            if (_windowMode is AppWindowMode.Fullscreen or AppWindowMode.Mini)
            {
                e.Handled = true;
                SetWindowMode(AppWindowMode.Normal);
            }

            return;
        }

        // Bare-key shortcuts must never interfere with text/IME input or combo pickers.
        var focused = RootGrid.XamlRoot is not null ? FocusManager.GetFocusedElement(RootGrid.XamlRoot) : null;
        if (focused is TextBox or ComboBox or PasswordBox || ctrlDown || altDown)
        {
            return;
        }

        switch (e.Key)
        {
            case VirtualKey.Left:
                e.Handled = true;
                await _session.StepSeekAsync(-RoomSessionController.DefaultStepSeekMs);
                break;

            case VirtualKey.Right:
                e.Handled = true;
                await _session.StepSeekAsync(RoomSessionController.DefaultStepSeekMs);
                break;

            case VirtualKey.Up:
                e.Handled = true;
                await StepVolumeAsync(+5);
                break;

            case VirtualKey.Down:
                e.Handled = true;
                await StepVolumeAsync(-5);
                break;

            case VirtualKey.Space:
                if (_session.CanPause)
                {
                    e.Handled = true;
                    await _session.TogglePauseAsync();
                    _session.SetNotice(_session.IsPaused ? "已暂停" : "继续播放", isError: false);
                }

                break;

            case VirtualKey.M:
                e.Handled = true;
                await _session.ToggleMuteAsync();
                _session.SetNotice(
                    _session.IsMuted ? "已静音" : $"取消静音（{_session.Volume}%）",
                    isError: false
                );
                break;
        }
    }

    private async Task StepVolumeAsync(int delta)
    {
        var current = _session.IsMuted ? 0 : _session.Volume;
        var next = Math.Clamp(current + delta, 0, 100);
        await _session.SetVolumeAsync(next);
        _session.SetNotice(next == 0 ? "已静音" : $"音量 {next}%", isError: false);
    }

    private async void OnReloadClick(object sender, RoutedEventArgs e)
    {
        MoreFlyout.Hide();
        await ReloadWithFeedbackAsync();
    }

    private Task ReloadWithFeedbackAsync()
    {
        if (_session.CanReload && _session.IsWorkerRunning)
        {
            var button = _windowMode == AppWindowMode.Mini ? MiniReloadButton : ReloadButton;
            Motion.Rotate((FontIcon)button.Content);
        }

        return _session.ReloadRoomAsync();
    }

    private async void OnMuteClick(object sender, RoutedEventArgs e) => await _session.ToggleMuteAsync();

    private async void OnVolumeSliderChanged(
        object sender,
        Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e
    )
    {
        if (!_syncingUi)
        {
            await _session.SetVolumeAsync((int)Math.Round(e.NewValue));
        }
    }

    private async void OnOpenExternalClick(object sender, RoutedEventArgs e)
    {
        if (_session.RoomUrl is { } uri)
        {
            await Launcher.LaunchUriAsync(uri);
        }
    }

    private async void OnRetryChatClick(object sender, RoutedEventArgs e) => await _session.RetryChatAsync();

    private async void OnWindowClosed(object sender, WindowEventArgs args)
    {
        if (_closing)
        {
            return;
        }

        _closing = true;
        StopMotion();
        if (_preferencesTimer.IsEnabled)
        {
            SavePreferences();
        }

        SetCursorHidden(false);
        _decoderPollTimer.Stop();
        _toastTimer.Stop();
        _chatFlushTimer.Stop();
        _hudIdleTimer.Stop();
        SyncDanmakuLoop();
        await CancelActiveQrLoginAsync();
        await _statusChecks.DisposeAsync();
        await _session.DisposeAsync();
        await _playback.DisposeAsync();
    }
}
