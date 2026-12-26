using System.Runtime.InteropServices;
using Livenook.Core;
using Livenook.Core.Session;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.UI;
using WinRT.Interop;

namespace Livenook.App;

public enum AppWindowMode
{
    Normal,
    Fullscreen,
    Mini,
}

public sealed partial class MainWindow
{
    private const uint WmNcMouseMove = 0x00A0;
    private static readonly IntPtr HtCaption = new(2);

    private AppWindow? _appWindow;
    private IntPtr _hwnd;
    private PlayerPreferences _preferences = PlayerPreferences.Load();
    private bool _switchingWindowMode;
    private AppWindowMode _windowMode = AppWindowMode.Normal;
    private bool _sidebarHidden;
    private bool _preFullscreenSidebarHidden;
    private bool _preMiniSidebarHidden;
    private bool _windowPinned;
    private bool _pointerInHud;
    private bool _pointerInStage;
    private bool _adjustingDock;
    private bool _cursorHidden;

    private bool _miniDragCandidate;
    private bool _miniDragging;
    private NativePoint _miniDragOriginCursor;
    private PointInt32 _miniDragOriginWindow;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int ShowCursor(bool bShow);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(
        IntPtr hWndParent,
        IntPtr hWndChildAfter,
        string? lpszClass,
        string? lpszWindow
    );

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private double RasterizationScale => GetDpiForWindow(_hwnd) / 96.0;

    private void InitializeAppWindow()
    {
        _hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(_hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);
        _appWindow.Title = RoomSessionController.AppName;
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Livenook.ico");
        if (File.Exists(iconPath))
        {
            _appWindow.SetIcon(iconPath);
        }

        ConfigureWindowHeader();
        WindowHeader.Loaded += (_, _) => UpdateCaptionInset();
        WindowHeader.SizeChanged += (_, _) => UpdateCaptionInset();
        RestoreWindowBounds(_appWindow, mini: false);
        _appWindow.Changed += OnAppWindowChanged;
        _appWindow.Closing += (window, _) => RememberWindowBounds(window);
        RememberWindowBounds(_appWindow);
    }

    private void ConfigureWindowHeader()
    {
        WindowHeader.Visibility = Visibility.Visible;
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(WindowHeader);
        if (_appWindow is null || !AppWindowTitleBar.IsCustomizationSupported())
        {
            return;
        }

        var bar = _appWindow.TitleBar;
        var surface = ((SolidColorBrush)Application.Current.Resources["SidebarSurface"]).Color;
        bar.ButtonBackgroundColor = bar.ButtonInactiveBackgroundColor = surface;
        bar.ButtonForegroundColor = Colors.White;
        bar.ButtonInactiveForegroundColor = DimTextBrush.Color;
        bar.ButtonHoverBackgroundColor = Color.FromArgb(255, 44, 49, 65);
        bar.ButtonPressedBackgroundColor = Color.FromArgb(255, 55, 62, 84);
        bar.ButtonHoverForegroundColor = bar.ButtonPressedForegroundColor = Colors.White;
    }

    private void UpdateCaptionInset()
    {
        if (_appWindow is null || _windowMode != AppWindowMode.Normal || _appWindow.TitleBar.RightInset <= 0)
        {
            return;
        }

        // WinUI 1.8 uses the native pixel inset as the template column's DIP width.
        // Limit just that column, leaving system buttons, hit testing and the drag area to WinUI.
        if (VisualTreeHelper.GetChildrenCount(WindowHeader) > 0
            && VisualTreeHelper.GetChild(WindowHeader, 0) is Grid root
            && root.FindName("RightPaddingColumn") is ColumnDefinition padding)
        {
            padding.MaxWidth = PlayerLayout.CaptionPadding(_appWindow.TitleBar.RightInset, RasterizationScale);
        }
    }

    private void UpdatePreferences(PlayerPreferences next)
    {
        if (next == _preferences || _closing)
        {
            return;
        }

        _preferences = next;
        _preferencesTimer.Stop();
        _preferencesTimer.Start();
    }

    private void SavePreferences()
    {
        _preferencesTimer.Stop();
        _preferences.Save();
    }

    private void OnAppWindowChanged(AppWindow window, AppWindowChangedEventArgs args)
    {
        if (!_closing && !_switchingWindowMode && (args.DidPositionChange || args.DidSizeChange || args.DidPresenterChange))
        {
            UpdateCaptionInset();
            RememberWindowBounds(window);
        }
    }

    private void RememberWindowBounds(AppWindow window)
    {
        if (
            _windowMode == AppWindowMode.Fullscreen
            || window.Presenter is not OverlappedPresenter presenter
            || presenter.State == OverlappedPresenterState.Minimized
        )
        {
            return;
        }

        var maximized = presenter.State == OverlappedPresenterState.Maximized;
        var position = window.Position;
        var size = window.Size;
        if (size.Width <= 0 || size.Height <= 0)
        {
            return;
        }

        var bounds = new WindowBounds(position.X, position.Y, size.Width, size.Height);
        if (_windowMode == AppWindowMode.Normal)
        {
            UpdatePreferences(_preferences with
            {
                NormalWindow = maximized ? _preferences.NormalWindow : bounds,
                IsMaximized = maximized,
            });
        }
        else if (!maximized)
        {
            UpdatePreferences(_preferences with { MiniWindow = bounds });
        }
    }

    private void RestoreWindowBounds(AppWindow window, bool mini)
    {
        var saved = mini ? _preferences.MiniWindow : _preferences.NormalWindow;
        if (saved is not { Width: > 0, Height: > 0 } bounds)
        {
            var scale = RasterizationScale;
            var size = new SizeInt32(
                (int)Math.Round((mini ? 560 : 1240) * scale),
                (int)Math.Round((mini ? 315 : 720) * scale)
            );
            bounds = new WindowBounds(window.Position.X, window.Position.Y, size.Width, size.Height);
        }

        // WorkArea is relative to the display. AppWindow positions are virtual-screen coordinates.
        var display = DisplayArea.GetFromRect(
            new RectInt32(bounds.X, bounds.Y, bounds.Width, bounds.Height),
            DisplayAreaFallback.Nearest
        );
        var area = display.WorkArea;
        var origin = display.OuterBounds;
        var rect = bounds.FitInside(new WindowBounds(origin.X + area.X, origin.Y + area.Y, area.Width, area.Height));
        var presenter = (OverlappedPresenter)window.Presenter;
        presenter.PreferredMinimumWidth = (int)Math.Round((mini ? 236 : 560) * RasterizationScale);
        if (presenter.State != OverlappedPresenterState.Restored)
        {
            presenter.Restore();
        }

        window.MoveAndResize(new RectInt32(rect.X, rect.Y, rect.Width, rect.Height));
        if (!mini && _preferences.IsMaximized)
        {
            presenter.Maximize();
        }
    }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e) => UpdateSidebarWidth(e.NewSize.Width);

    private void UpdateSidebarWidth(double width)
    {
        var sidebar = PlayerLayout.SidebarWidth(width);
        SidebarColumn.Width = new GridLength(SidebarGrid.Visibility == Visibility.Collapsed ? 0 : sidebar);
        FavoritesButtonText.Visibility = sidebar < 320 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnStageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateDockLayout();
        if (DanmakuSettingsFlyout.IsOpen)
        {
            SizeDanmakuPanel();
        }
    }

    private void UpdateDockLayout()
    {
        var layout = new PlayerLayout(StageGrid.ActualWidth);
        var playback = _session.IsVideoVisible || _session.CanReload || _session.CanReturnToLive;
        var history = _session.CanSeek || _session.IsDirectPlayback;
        var overflow = layout.Overflow && playback;
        if (!overflow && MoreFlyout.IsOpen)
        {
            MoreFlyout.Hide();
        }

        BottomDock.HorizontalAlignment = playback ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
        BottomDock.Margin = layout.Compact ? new Thickness(8, 0, 8, 12) : new Thickness(12, 0, 12, 12);
        var inset = layout.Compact ? 6 : 10;
        BottomDock.Padding = new Thickness(inset, _session.CanSeek ? 2 : 5, inset, 5);
        DockActions.ColumnSpacing = !playback ? 0 : layout.Compact ? 4 : 8;
        Transport.ColumnSpacing = PlaybackOptions.Spacing = layout.Compact ? 2 : 4;
        QualityButtonText.MaxWidth = layout.QualityWidth;
        VolumeSlider.Width = layout.VolumeWidth;

        TimelineRow.Visibility = _session.CanSeek ? Visibility.Visible : Visibility.Collapsed;
        NarrowPositionText.Visibility = layout.ShowPositionInToolbar ? Visibility.Collapsed : Visibility.Visible;
        Transport.Visibility = playback ? Visibility.Visible : Visibility.Collapsed;
        PauseButton.Visibility = _session.IsVideoVisible ? Visibility.Visible : Visibility.Collapsed;
        PositionText.Visibility = _session.IsVideoVisible && layout.ShowPositionInToolbar
            ? Visibility.Visible : Visibility.Collapsed;
        HistoryText.Visibility = history && layout.ShowHistory ? Visibility.Visible : Visibility.Collapsed;
        ReloadButton.Visibility = VolumeSlider.Visibility = overflow ? Visibility.Collapsed : Visibility.Visible;
        LiveButton.Visibility = !overflow && _session.CanReturnToLive ? Visibility.Visible : Visibility.Collapsed;
        MoreButton.Visibility = overflow ? Visibility.Visible : Visibility.Collapsed;
        MoreLiveButton.Visibility = _session.CanReturnToLive ? Visibility.Visible : Visibility.Collapsed;
        MoreHistoryText.Visibility = history ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetWindowMode(AppWindowMode mode, bool announce = true)
    {
        if (_appWindow is null || _windowMode == mode)
        {
            return;
        }

        if (mode == AppWindowMode.Mini && _windowMode == AppWindowMode.Fullscreen)
        {
            if (announce)
            {
                _session.SetNotice("请先退出全屏再进入小窗模式", isError: false);
            }

            return;
        }

        CaptureChatReadingAnchor();
        RememberWindowBounds(_appWindow);
        _switchingWindowMode = true;
        try
        {
            ApplyWindowMode(_appWindow, mode, announce);
        }
        finally
        {
            _switchingWindowMode = false;
            RememberWindowBounds(_appWindow);
        }
    }

    private void ApplyWindowMode(AppWindow window, AppWindowMode mode, bool announce)
    {
        if (_windowMode == AppWindowMode.Normal)
        {
            SetTitleBar(null);
            ExtendsContentIntoTitleBar = false;
            WindowHeader.Visibility = Visibility.Collapsed;
        }

        var previous = _windowMode;
        _windowMode = mode;
        var mini = mode == AppWindowMode.Mini;
        _pointerInHud = _adjustingDock = false;
        ShowSurface(mini ? BottomDock : MiniDock, false, instant: true);
        SetHudVisible(true, instant: true);
        MiniButton.Visibility = mode == AppWindowMode.Fullscreen ? Visibility.Collapsed : Visibility.Visible;
        var fullscreenAction = mode == AppWindowMode.Fullscreen ? "退出全屏" : "进入全屏";
        AutomationProperties.SetName(FullscreenButton, fullscreenAction);
        ToolTipService.SetToolTip(FullscreenButton, $"{fullscreenAction}（F11）");
        SidebarToggleButton.Visibility = mini ? Visibility.Collapsed : Visibility.Visible;
        MiniIcon.Foreground = mini ? AccentBrush : WhiteBrush;
        AutomationProperties.SetName(MiniButton, mini ? "退出小窗模式" : "小窗模式");
        ToolTipService.SetToolTip(MiniButton, mini ? "退出小窗模式（Esc）" : "小窗模式（Ctrl+Shift+P）");
        ResetMiniDrag();
        _hudIdleTimer.Stop();
        SetCursorHidden(false);

        switch (mode)
        {
            case AppWindowMode.Normal:
            {
                var overlapped = OverlappedPresenter.Create();
                overlapped.IsAlwaysOnTop = _windowPinned;
                overlapped.IsResizable = true;
                window.SetPresenter(overlapped);
                ConfigureWindowHeader();
                RestoreWindowBounds(window, mini: false);

                var restoreHidden = previous == AppWindowMode.Fullscreen
                    ? _preFullscreenSidebarHidden
                    : _preMiniSidebarHidden;
                SetSidebarHidden(restoreHidden);

                FullscreenIcon.Glyph = "\uE740";
                if (announce && previous == AppWindowMode.Mini)
                {
                    _session.SetNotice("已退出小窗模式", isError: false);
                }

                break;
            }

            case AppWindowMode.Fullscreen:
            {
                _preFullscreenSidebarHidden = previous == AppWindowMode.Mini
                    ? _preMiniSidebarHidden
                    : _sidebarHidden;
                SetSidebarHidden(true);
                window.SetPresenter(AppWindowPresenterKind.FullScreen);

                FullscreenIcon.Glyph = "\uE73F";
                ResetHudIdleTimerIfNeeded();
                break;
            }

            case AppWindowMode.Mini:
            {
                _preMiniSidebarHidden = _sidebarHidden;
                SetSidebarHidden(true);
                var overlapped = OverlappedPresenter.Create();
                overlapped.SetBorderAndTitleBar(true, false);
                overlapped.IsAlwaysOnTop = true;
                overlapped.IsResizable = true;
                window.SetPresenter(overlapped);
                RestoreWindowBounds(window, mini: true);

                if (announce)
                {
                    _session.SetNotice("已进入小窗模式（双击或按 Esc 退出）", isError: false);
                }

                break;
            }
        }

        SyncViewFromSession();
    }

    private void SetSidebarHidden(bool hidden, bool instant = false)
    {
        if (hidden && !_switchingWindowMode)
        {
            CaptureChatReadingAnchor();
        }

        _sidebarHidden = hidden;
        SidebarGrid.IsHitTestVisible = !hidden;
        ShowSurface(SidebarGrid, !hidden, 200, 150, x: hidden ? 12 : 16, instant: instant || _switchingWindowMode);
        if (!hidden)
        {
            UpdateSidebarWidth(RootGrid.ActualWidth);
        }

        SidebarToggleIcon.Glyph = hidden ? "\uE8A0" : "\uE89F";
        SidebarToggleIcon.Foreground = Motion.Tint(SidebarToggleIcon.Foreground, hidden ? AccentBrush : WhiteBrush);
        var action = hidden ? "展开侧边栏" : "收起侧边栏";
        AutomationProperties.SetName(SidebarToggleButton, action);
        ToolTipService.SetToolTip(SidebarToggleButton, $"{action}（Ctrl+B）");
        if (!hidden)
        {
            QueueChatLayoutRestore();
        }
    }

    private void ToggleWindowPin()
    {
        if (_windowMode != AppWindowMode.Normal || _appWindow?.Presenter is not OverlappedPresenter overlapped)
        {
            return;
        }

        _windowPinned = !_windowPinned;
        overlapped.IsAlwaysOnTop = _windowPinned;
        PinIcon.Foreground = Motion.Tint(PinIcon.Foreground, _windowPinned ? AccentBrush : WhiteBrush);
        SyncGlyph(PinIcon, _windowPinned ? "\uE77A" : "\uE718");
        var label = _windowPinned ? "取消窗口置顶" : "窗口置顶";
        AutomationProperties.SetName(PinButton, label);
        ToolTipService.SetToolTip(PinButton, label);
        _session.SetNotice(_windowPinned ? "已开启窗口置顶" : "已取消窗口置顶", isError: false);
    }

    private void SetCursorHidden(bool hidden)
    {
        if (_cursorHidden == hidden)
        {
            return;
        }

        _cursorHidden = hidden;
        ShowCursor(!hidden);
    }

    private void RevealHud()
    {
        SetCursorHidden(false);
        SetHudVisible(true);
        ResetHudIdleTimerIfNeeded();
    }

    private bool HasHudKeyboardFocus =>
        RootGrid.XamlRoot is { } root
        && FocusManager.GetFocusedElement(root) is Control { FocusState: FocusState.Keyboard } control
        && (IsDescendantOf(control, BottomDock) || IsDescendantOf(control, TopBar) || IsDescendantOf(control, MiniDock));

    private bool HudInUse => _pointerInHud || _adjustingDock || _session.IsDraggingTimeline
        || IsDockFlyoutOpen || HasActiveModalDialog || HasHudKeyboardFocus;

    private void UpdateNormalHud()
    {
        if (!_closing && _windowMode == AppWindowMode.Normal)
        {
            SetHudVisible(_session.IsWelcomeVisible || _pointerInStage || HudInUse, instant: _switchingWindowMode);
        }
    }

    private void OnHudFocusChanged(object sender, RoutedEventArgs e) => ResetHudIdleTimerIfNeeded();

    private void OnDockPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _adjustingDock = true;
        _hudIdleTimer.Stop();
    }

    private void OnDockPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        _adjustingDock = false;
        ResetHudIdleTimerIfNeeded();
    }

    private bool CanAutoHideFullscreenHud => !_closing && _windowMode == AppWindowMode.Fullscreen && !HudInUse;

    private void ResetHudIdleTimerIfNeeded()
    {
        UpdateNormalHud();
        UpdateMiniHud();
        _hudIdleTimer.Stop();
        if (CanAutoHideFullscreenHud)
        {
            _hudIdleTimer.Start();
        }
    }

    private void OnHudIdleTick(object? sender, object e)
    {
        _hudIdleTimer.Stop();
        if (!CanAutoHideFullscreenHud)
        {
            return;
        }

        SetHudVisible(false);
        SetCursorHidden(true);
    }

    private void OnStagePointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _pointerInStage = true;
        UpdateNormalHud();
        if (_windowMode is AppWindowMode.Fullscreen or AppWindowMode.Mini)
        {
            RevealHud();
        }
    }

    private void OnStagePointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_windowMode == AppWindowMode.Fullscreen)
        {
            RevealHud();
            return;
        }

        if (!_miniDragCandidate || _windowMode != AppWindowMode.Mini || _appWindow is null)
        {
            return;
        }

        if (!e.GetCurrentPoint(StageGrid).Properties.IsLeftButtonPressed)
        {
            EndMiniDrag(e.Pointer);
            return;
        }

        if (!GetCursorPos(out var cursor))
        {
            return;
        }

        var dx = cursor.X - _miniDragOriginCursor.X;
        var dy = cursor.Y - _miniDragOriginCursor.Y;
        if (!_miniDragging)
        {
            if (dx * dx + dy * dy < 16)
            {
                return;
            }

            _miniDragging = true;
            StageGrid.CapturePointer(e.Pointer);
        }

        _appWindow.Move(new PointInt32(_miniDragOriginWindow.X + dx, _miniDragOriginWindow.Y + dy));
    }

    private void OnStagePointerExited(object sender, PointerRoutedEventArgs e)
    {
        _pointerInStage = false;
        _pointerInHud = false;
        UpdateNormalHud();
        UpdateMiniHud();
    }

    private void UpdateMiniHud()
    {
        if (_windowMode == AppWindowMode.Mini && !_miniDragging && !_switchingWindowMode && !_closing)
        {
            SetHudVisible(_pointerInStage || HudInUse);
        }
    }

    private void OnHudPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _pointerInHud = true;
        _hudIdleTimer.Stop();
        SetCursorHidden(false);
    }

    private void OnHudPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _pointerInHud = false;
        ResetHudIdleTimerIfNeeded();
    }

    private void OnStageDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        e.Handled = true;
        SetWindowMode(_windowMode == AppWindowMode.Normal ? AppWindowMode.Fullscreen : AppWindowMode.Normal);
    }

    private void OnStagePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_windowMode != AppWindowMode.Mini || _appWindow is null)
        {
            return;
        }

        var source = e.OriginalSource as DependencyObject;
        if (IsDescendantOf(source, MiniDock) || IsDescendantOf(source, WindowActions))
        {
            return;
        }

        if (e.GetCurrentPoint(StageGrid).Properties.IsLeftButtonPressed && GetCursorPos(out var cursor))
        {
            _miniDragCandidate = true;
            _miniDragging = false;
            _miniDragOriginCursor = cursor;
            _miniDragOriginWindow = _appWindow.Position;
        }
    }

    private void OnStagePointerReleased(object sender, PointerRoutedEventArgs e) => EndMiniDrag(e.Pointer);

    private void EndMiniDrag(Pointer pointer)
    {
        if (_miniDragging)
        {
            StageGrid.ReleasePointerCapture(pointer);
        }

        ResetMiniDrag();
        UpdateMiniHud();
    }

    private void ResetMiniDrag()
    {
        _miniDragCandidate = false;
        _miniDragging = false;
    }

    private static bool IsDescendantOf(DependencyObject? source, DependencyObject ancestor)
    {
        for (var current = source; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }
        }

        return false;
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        _windowActive = args.WindowActivationState != WindowActivationState.Deactivated;
        SyncLivePulse();
        if (!_windowActive)
        {
            ResetMiniDrag();
            _adjustingDock = false;
            _hudIdleTimer.Stop();
            SetCursorHidden(false);
        }
        else
        {
            ResetHudIdleTimerIfNeeded();
        }
    }

    private void OnPinClick(object sender, RoutedEventArgs e) => ToggleWindowPin();

    // WinUI 3's InputNonClientPointerSource can leave Minimize highlighted when the pointer jumps
    // straight from the caption button into a TitleBar passthrough hole; notify it on entry.
    private void OnPinPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (_hwnd == IntPtr.Zero || !GetCursorPos(out var cursor))
        {
            return;
        }

        var ncSource = FindWindowEx(_hwnd, IntPtr.Zero, "InputNonClientPointerSource", null);
        if (ncSource == IntPtr.Zero)
        {
            return;
        }

        var lParam = (IntPtr)unchecked((int)(((uint)(cursor.Y & 0xFFFF) << 16) | (uint)(cursor.X & 0xFFFF)));
        PostMessage(ncSource, WmNcMouseMove, HtCaption, lParam);
    }

    private void ToggleWindowMode(AppWindowMode mode) =>
        SetWindowMode(_windowMode == mode ? AppWindowMode.Normal : mode);

    private void OnMiniClick(object sender, RoutedEventArgs e) => ToggleWindowMode(AppWindowMode.Mini);

    private void OnFullscreenClick(object sender, RoutedEventArgs e) => ToggleWindowMode(AppWindowMode.Fullscreen);

    private void OnSidebarToggleClick(object sender, RoutedEventArgs e) => ToggleSidebar();

    private void ToggleSidebar()
    {
        if (_windowMode == AppWindowMode.Mini)
        {
            EnsureRoomInputVisible();
            return;
        }

        SetSidebarHidden(!_sidebarHidden);
    }
}
