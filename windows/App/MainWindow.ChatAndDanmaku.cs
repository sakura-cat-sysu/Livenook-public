using System.Diagnostics;
using System.Numerics;
using Livenook.Core.Chat;
using Livenook.Core.Danmaku;
using Livenook.Core.Session;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Livenook.App;

public sealed partial class MainWindow
{
    private const int MaxDanmakuPoolSize = 48;

    private sealed class BulletVisualHost
    {
        public required Grid Root { get; init; }
        public required TextBlock ShadowText { get; init; }
        public required TextBlock MainText { get; init; }
        public required Visual Visual { get; init; }
    }

    private readonly Dictionary<long, BulletVisualHost> _activeBulletVisuals = [];
    private readonly Stack<BulletVisualHost> _bulletPool = new();
    private readonly HashSet<TextBlock> _selectedChatLines = [];
    private readonly TextBlock _danmakuMeasureProbe = new() { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };

    private bool _danmakuLoopRunning;
    private bool? _lastDanmakuEnabled;
    private long _lastDanmakuRenderTicks;
    private bool _programmaticChatScroll;
    private bool _chatLayoutPending;
    private (FrameworkElement Line, double Offset)? _chatReadingAnchor;

    private void SyncChatStatus()
    {
        OpenExternalButton.Visibility = _session.CanOpenExternal ? Visibility.Visible : Visibility.Collapsed;
        RetryChatButton.Visibility = _session.CanRetryChat ? Visibility.Visible : Visibility.Collapsed;

        if (ChatStatusText.Text != _session.ChatStatusText)
        {
            ChatStatusText.Text = _session.ChatStatusText;
            Motion.FadeIn(ChatStatusText, 0.5f);
        }

        ChatStatusText.Visibility = string.IsNullOrEmpty(_session.ChatStatusText) ? Visibility.Collapsed : Visibility.Visible;
        ChatPlaceholderTitle.Text = _session.ChatPlaceholderTitle;
        ChatPlaceholderHint.Text = _session.ChatPlaceholderHint;
    }

    private void OnChatMessageReceived(ChatMessageItem message)
    {
        if (_chatBuffer.Enqueue(message.Name, message.Text) && !_chatFlushTimer.IsEnabled)
        {
            _chatFlushTimer.Start();
        }
    }

    private void OnChatFlushTick(object? sender, object e)
    {
        _chatFlushTimer.Stop();
        if (_closing || !_chatBuffer.HasPending)
        {
            return;
        }

        var pinnedNow = !_sidebarHidden && !_chatLayoutPending && !_switchingWindowMode && IsChatPinnedToBottom();
        var hasSelection = HasActiveChatSelection();
        var result = _chatBuffer.Flush(pinnedNow, hasSelection);
        if (result.Added.Count == 0)
        {
            return;
        }

        var savedOffset = ChatScrollViewer.VerticalOffset;
        double removedHeight = 0;

        _programmaticChatScroll = true;
        try
        {
            if (result.TrimmedFromFront > 0)
            {
                var removeCount = Math.Min(result.TrimmedFromFront, ChatStackPanel.Children.Count);
                for (var i = 0; i < removeCount; i++)
                {
                    if (ChatStackPanel.Children[i] is FrameworkElement fe)
                    {
                        removedHeight += fe.ActualHeight + ChatStackPanel.Spacing;
                    }
                }

                TrimChatStackFront(removeCount);
            }

            // A single burst can exceed the retention limit even after all old rows are removed.
            var firstRetained = Math.Max(0, result.Added.Count - _chatBuffer.Entries.Count);
            for (var i = firstRetained; i < result.Added.Count; i++)
            {
                ChatStackPanel.Children.Add(CreateChatLine(result.Added[i]));
            }

            if (ChatScrollViewer.Visibility != Visibility.Visible)
            {
                ShowSurface(ChatPlaceholder, false, exit: 150, instant: _sidebarHidden);
                ShowSurface(ChatScrollViewer, true, instant: _sidebarHidden);
            }

            if (result.ShouldScrollToBottom)
            {
                ShowUnreadPill(false);
                if (!_sidebarHidden && !_chatLayoutPending)
                {
                    ScrollChatToBottom();
                }
            }
            else
            {
                if (removedHeight > 0)
                {
                    ChatScrollViewer.UpdateLayout();
                    var adjusted = Math.Max(0, savedOffset - removedHeight);
                    ChatScrollViewer.ChangeView(null, adjusted, null, disableAnimation: true);
                }

                if (result.ShowUnreadPill)
                {
                    LatestPillButton.Content = $"↓  {result.UnreadCount} 条新消息";
                    ShowUnreadPill(true);
                }
            }
        }
        finally
        {
            _programmaticChatScroll = false;
        }

        if (result.DanmakuTexts.Count > 0)
        {
            FeedDanmaku(result.DanmakuTexts);
        }
    }

    private TextBlock CreateChatLine(ChatEntry entry)
    {
        var tb = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            FontSize = 13,
            LineHeight = 20,
            SelectionHighlightColor = ChatSelectionBrush,
        };
        tb.SelectionChanged += OnChatLineSelectionChanged;

        var color = SenderBrushes[Math.Clamp(entry.ColorIndex, 0, SenderBrushes.Length - 1)];
        tb.Inlines.Add(new Run
        {
            Text = entry.Sender + "  ",
            Foreground = color,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        });
        tb.Inlines.Add(new Run
        {
            Text = entry.Text,
            Foreground = ChatTextBrush,
        });
        return tb;
    }

    private void OnChatLineSelectionChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBlock tb)
        {
            return;
        }

        if (string.IsNullOrEmpty(tb.SelectedText))
        {
            _selectedChatLines.Remove(tb);
        }
        else
        {
            _selectedChatLines.Add(tb);
        }
    }

    private bool IsChatPinnedToBottom() =>
        ChatScrollViewer.Visibility != Visibility.Visible
        || ChatScrollViewer.ScrollableHeight - ChatScrollViewer.VerticalOffset <= 20.0;

    private bool HasActiveChatSelection() => _selectedChatLines.Count > 0;

    private void OnChatScrollViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_programmaticChatScroll || HasActiveChatSelection())
        {
            return;
        }

        var pinned = IsChatPinnedToBottom();
        var reflowing = _chatLayoutPending || _switchingWindowMode;
        var trimmed = _chatBuffer.OnUserScrolled(pinned, reflowing, _sidebarHidden);
        if (reflowing || _sidebarHidden)
        {
            return;
        }

        if (trimmed > 0)
        {
            TrimChatStackFront(trimmed);
            ScrollChatToBottom();
        }

        if (pinned)
        {
            ShowUnreadPill(false);
        }
    }

    private void CaptureChatReadingAnchor()
    {
        if (_sidebarHidden || _chatLayoutPending || (_chatBuffer.FollowsBottom && !HasActiveChatSelection()))
        {
            return;
        }

        // Wrapped rows can change height when switching between a window and fullscreen.
        var offset = ChatScrollViewer.VerticalOffset;
        foreach (FrameworkElement line in ChatStackPanel.Children)
        {
            if (offset < line.ActualHeight + ChatStackPanel.Spacing)
            {
                _chatReadingAnchor = (line, offset);
                break;
            }

            offset -= line.ActualHeight + ChatStackPanel.Spacing;
        }
    }

    private void OnChatViewportSizeChanged(object sender, SizeChangedEventArgs e) => QueueChatLayoutRestore();

    private void QueueChatLayoutRestore()
    {
        if (_closing || _sidebarHidden || _chatLayoutPending || _chatBuffer.Entries.Count == 0)
        {
            return;
        }

        // SizeChanged runs before the last wrapped line has its final height. Coalesce changes
        // from the presenter, sidebar and viewport before reading ScrollableHeight.
        var sessionId = _session.SessionId;
        _chatLayoutPending = DispatcherQueue.TryEnqueue(() =>
        {
            if (_closing || sessionId != _session.SessionId)
            {
                return;
            }

            try
            {
                if (_sidebarHidden || ChatScrollViewer.Visibility != Visibility.Visible)
                {
                    return;
                }

                if (_chatBuffer.FollowsBottom && !HasActiveChatSelection())
                {
                    ScrollChatToBottom();
                }
                else if (_chatReadingAnchor is { } anchor && anchor.Line.Parent == ChatStackPanel)
                {
                    ChatScrollViewer.UpdateLayout();
                    var top = anchor.Line.TransformToVisual(ChatStackPanel).TransformPoint(default).Y;
                    ChatScrollViewer.ChangeView(null, top + anchor.Offset, null, disableAnimation: true);
                }

                _chatReadingAnchor = null;
            }
            finally
            {
                _chatLayoutPending = false;
            }
        });
    }

    private void OnLatestPillClick(object sender, RoutedEventArgs e)
    {
        var trimmed = _chatBuffer.JumpToLatest();
        if (trimmed > 0)
        {
            TrimChatStackFront(trimmed);
        }

        ShowUnreadPill(false);
        ScrollChatToBottom();
    }

    private void ScrollChatToBottom()
    {
        var wasScrolling = _programmaticChatScroll;
        _programmaticChatScroll = true;
        try
        {
            ChatScrollViewer.UpdateLayout();
            ChatScrollViewer.ChangeView(null, ChatScrollViewer.ScrollableHeight, null, disableAnimation: true);
        }
        finally
        {
            _programmaticChatScroll = wasScrolling;
        }
    }

    private void TrimChatStackFront(int count)
    {
        var removeCount = Math.Min(count, ChatStackPanel.Children.Count);
        for (var i = 0; i < removeCount; i++)
        {
            if (ChatStackPanel.Children[0] is TextBlock tb)
            {
                _selectedChatLines.Remove(tb);
            }

            ChatStackPanel.Children.RemoveAt(0);
        }
    }

    private void ResetChatView()
    {
        _chatFlushTimer.Stop();
        _chatLayoutPending = false;
        _chatReadingAnchor = null;
        _chatBuffer.Clear();
        _selectedChatLines.Clear();
        ChatStackPanel.Children.Clear();
        ShowUnreadPill(false, instant: true);
        ShowSurface(ChatScrollViewer, false, instant: true);
        ShowSurface(ChatPlaceholder, true, instant: _sidebarHidden);
    }

    private void SyncDanmakuVisibility() =>
        DanmakuCanvas.Visibility = _danmaku.Config.Enabled && !_session.IsReplayMode
            ? Visibility.Visible
            : Visibility.Collapsed;

    private void FeedDanmaku(IReadOnlyList<string> texts)
    {
        if (!_session.FollowingLive || !_danmaku.IsVisibleAndRunning)
        {
            return;
        }

        var nowSec = _clock.MonotonicNow.TotalSeconds;
        var spawned = _danmaku.Enqueue(texts, nowSec, MeasureDanmakuText);
        if (spawned is not null)
        {
            AttachBulletVisual(spawned);
        }

        SyncDanmakuLoop();
    }

    private (double Width, double Height) MeasureDanmakuText(string text, double fontSize)
    {
        _danmakuMeasureProbe.Text = text;
        _danmakuMeasureProbe.FontSize = fontSize;
        _danmakuMeasureProbe.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        return (
            Math.Ceiling(_danmakuMeasureProbe.DesiredSize.Width) + 8.0,
            Math.Ceiling(_danmakuMeasureProbe.DesiredSize.Height) + 4.0
        );
    }

    private BulletVisualHost AcquireBulletVisual(DanmakuBulletState bullet)
    {
        BulletVisualHost host;
        if (_bulletPool.Count > 0)
        {
            host = _bulletPool.Pop();
        }
        else
        {
            var shadow = new TextBlock
            {
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = BulletStrokeBrush,
                Margin = new Thickness(1.4, 1.4, 0, 0),
                IsHitTestVisible = false,
            };
            var main = new TextBlock
            {
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = WhiteBrush,
                IsHitTestVisible = false,
            };
            var root = new Grid { IsHitTestVisible = false };
            root.Children.Add(shadow);
            root.Children.Add(main);
            var visual = ElementCompositionPreview.GetElementVisual(root);
            host = new BulletVisualHost
            {
                Root = root,
                ShadowText = shadow,
                MainText = main,
                Visual = visual,
            };
        }

        host.ShadowText.Text = host.MainText.Text = bullet.Text;
        host.ShadowText.FontSize = host.MainText.FontSize = _danmaku.Config.FontSize;
        host.Visual.Offset = new Vector3((float)bullet.X, (float)bullet.Y, 0);
        return host;
    }

    private void AttachBulletVisual(DanmakuBulletState bullet)
    {
        var host = AcquireBulletVisual(bullet);
        _activeBulletVisuals[bullet.Id] = host;
        DanmakuCanvas.Children.Add(host.Root);
    }

    private void RecycleDanmakuIds(IReadOnlyList<long> ids)
    {
        if (ids.Count == 0)
        {
            return;
        }

        foreach (var id in ids)
        {
            if (_activeBulletVisuals.Remove(id, out var host))
            {
                DanmakuCanvas.Children.Remove(host.Root);
                if (_bulletPool.Count < MaxDanmakuPoolSize)
                {
                    _bulletPool.Push(host);
                }
            }
        }
    }

    private void SyncDanmakuLoop()
    {
        var shouldRun = !_closing && _danmaku.HasWork;
        if (shouldRun && !_danmakuLoopRunning)
        {
            _danmakuLoopRunning = true;
            _lastDanmakuRenderTicks = 0;
            CompositionTarget.Rendering += OnDanmakuRendering;
        }
        else if (!shouldRun && _danmakuLoopRunning)
        {
            _danmakuLoopRunning = false;
            _lastDanmakuRenderTicks = 0;
            CompositionTarget.Rendering -= OnDanmakuRendering;
        }
    }

    private void OnDanmakuRendering(object? sender, object e)
    {
        if (_closing || !_danmaku.HasWork)
        {
            SyncDanmakuLoop();
            return;
        }

        var nowTicks = Stopwatch.GetTimestamp();
        var dt = _lastDanmakuRenderTicks == 0
            ? 1.0 / 60.0
            : (nowTicks - _lastDanmakuRenderTicks) / (double)Stopwatch.Frequency;
        _lastDanmakuRenderTicks = nowTicks;

        var step = _danmaku.Step(dt, _clock.MonotonicNow.TotalSeconds, MeasureDanmakuText);
        RecycleDanmakuIds(step.RemovedIds);
        if (step.Spawned is not null)
        {
            AttachBulletVisual(step.Spawned);
        }

        SyncActiveBullets();
        if (!step.HasWork)
        {
            SyncDanmakuLoop();
        }
    }

    private void OnDanmakuCanvasSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var removed = _danmaku.SetViewportSize(e.NewSize.Width, e.NewSize.Height);
        RecycleDanmakuIds(removed);
        SyncActiveBullets();
    }

    private void SyncActiveBullets(bool fontChanged = false)
    {
        foreach (var bullet in _danmaku.ActiveBullets)
        {
            if (_activeBulletVisuals.TryGetValue(bullet.Id, out var host))
            {
                if (fontChanged)
                {
                    host.ShadowText.FontSize = host.MainText.FontSize = _danmaku.Config.FontSize;
                }

                host.Visual.Offset = new Vector3((float)bullet.X, (float)bullet.Y, 0);
            }
        }
    }

    private void ApplyDanmakuConfig(DanmakuConfig next, bool showToast = false)
    {
        _danmakuStore.Update(next);
        var effective = _danmakuStore.Config;
        var relayout = _danmaku.ApplyConfig(effective, MeasureDanmakuText);
        RecycleDanmakuIds(relayout.RemovedIds);

        SyncDanmakuVisibility();
        SyncActiveBullets(relayout.FontChanged);
        SyncDanmakuUiFromConfig();
        SyncDanmakuLoop();

        if (showToast)
        {
            _session.SetNotice(effective.Enabled ? "已开启弹幕" : "已关闭弹幕", isError: false);
        }
    }

    private void SyncDanmakuUiFromConfig()
    {
        var cfg = _danmakuStore.Config;
        var wasSyncing = _syncingUi;
        _syncingUi = true;
        try
        {
            DanmakuCanvas.Opacity = cfg.Opacity;
            var toggleLabel = cfg.Enabled ? "关闭弹幕" : "开启弹幕";
            if (_lastDanmakuEnabled != cfg.Enabled)
            {
                _lastDanmakuEnabled = cfg.Enabled;
                DanmakuToggleButton.Foreground = MiniDanmakuButton.Foreground =
                    Motion.Tint(DanmakuToggleButton.Foreground, cfg.Enabled ? AccentBrush : DimTextBrush);
            }

            AutomationProperties.SetName(DanmakuToggleButton, toggleLabel);
            AutomationProperties.SetName(MiniDanmakuButton, toggleLabel);
            ToolTipService.SetToolTip(DanmakuToggleButton, $"{toggleLabel}（Ctrl+Shift+D）");
            ToolTipService.SetToolTip(MiniDanmakuButton, toggleLabel);

            DanmakuEnabledSwitch.IsOn = cfg.Enabled;
            var opacityPercent = Math.Round(cfg.Opacity * 100.0);
            DanmakuOpacitySlider.Value = opacityPercent;
            DanmakuOpacityValueText.Text = $"{opacityPercent:0}%";
            DanmakuFontSizeSlider.Value = cfg.FontSize;
            DanmakuFontSizeValueText.Text = $"{cfg.FontSize:0} px";
            ((RadioButton)DanmakuAreaPicker.Children[(int)cfg.Area]).IsChecked = true;
            ((RadioButton)DanmakuSpeedPicker.Children[(int)cfg.Speed]).IsChecked = true;
            ((RadioButton)DanmakuDensityPicker.Children[(int)cfg.Density]).IsChecked = true;
            DanmakuDedupSwitch.IsOn = cfg.DedupSpam;

            // Slider changes must not rebuild the chips or reset their scroll position.
            if (BlockedKeywordsList.ItemsSource is not IReadOnlyList<string> shown
                || !shown.SequenceEqual(cfg.BlockedKeywords))
            {
                BlockedKeywordsList.ItemsSource = cfg.BlockedKeywords;
                KeywordScroller.Visibility = cfg.BlockedKeywords.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            }
        }
        finally
        {
            _syncingUi = wasSyncing;
        }
    }

    private void OnResetDanmakuClick(object sender, RoutedEventArgs e) =>
        ApplyDanmakuConfig(DanmakuConfig.Defaults);

    private void OnDanmakuToggleClick(object sender, RoutedEventArgs e) => ToggleDanmaku();

    private void ToggleDanmaku() =>
        ApplyDanmakuConfig(_danmakuStore.Config with { Enabled = !_danmakuStore.Config.Enabled }, showToast: true);

    private void OnDanmakuSettingChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingUi)
        {
            return;
        }

        ApplyDanmakuConfig(_danmakuStore.Config with
        {
            Enabled = DanmakuEnabledSwitch.IsOn,
            DedupSpam = DanmakuDedupSwitch.IsOn,
        });
    }

    private void OnDanmakuSliderChanged(
        object sender,
        Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e
    )
    {
        if (_syncingUi)
        {
            return;
        }

        ApplyDanmakuConfig(_danmakuStore.Config with
        {
            Opacity = DanmakuOpacitySlider.Value / 100.0,
            FontSize = DanmakuFontSizeSlider.Value,
        });
    }

    private void OnAddKeywordClick(object sender, RoutedEventArgs e) => AddBlockedKeywordFromInput();

    private void OnKeywordInputKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            AddBlockedKeywordFromInput();
        }
    }

    private void AddBlockedKeywordFromInput()
    {
        var word = KeywordInputBox.Text.Trim();
        if (string.IsNullOrEmpty(word))
        {
            return;
        }

        var nextList = _danmakuStore.Config.BlockedKeywords.Append(word).ToList();
        KeywordInputBox.Text = string.Empty;
        ApplyDanmakuConfig(_danmakuStore.Config with { BlockedKeywords = nextList });
    }

    private void OnRemoveKeywordClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: string word })
        {
            var nextList = _danmakuStore.Config.BlockedKeywords
                .Where(w => !string.Equals(w, word, StringComparison.Ordinal))
                .ToList();
            ApplyDanmakuConfig(_danmakuStore.Config with { BlockedKeywords = nextList });
        }
    }

    private void OnDanmakuSettingsOpening(object? sender, object e) => SizeDanmakuPanel();

    private void SizeDanmakuPanel()
    {
        DanmakuPanel.Width = Math.Clamp(StageGrid.ActualWidth - 58, 238, 316);
        DanmakuPanel.MaxHeight = Math.Max(100, StageGrid.ActualHeight - BottomDock.ActualHeight - 76);
    }

    private bool IsDockFlyoutOpen => DanmakuSettingsFlyout.IsOpen || QualityMenu.IsOpen || MoreFlyout.IsOpen;

    private void OnDockFlyoutOpened(object? sender, object e)
    {
        _hudIdleTimer.Stop();
        SetCursorHidden(false);
    }

    private void OnDockFlyoutClosed(object? sender, object e) => ResetHudIdleTimerIfNeeded();
}
