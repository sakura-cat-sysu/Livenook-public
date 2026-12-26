using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.UI.ViewManagement;

namespace Livenook.App;

public sealed partial class MainWindow
{
    private sealed record SurfaceMotion(bool Show, CompositionAnimationGroup Group);

    private readonly Dictionary<FrameworkElement, SurfaceMotion> _surfaceMotions = [];
    private bool _hudVisible = true;
    private CompositionAnimationGroup? _livePulse;
    private bool _windowActive = true;

    private void InitializeMotion()
    {
        Motion.Settings.AnimationsEnabledChanged += OnAnimationsEnabledChanged;
        WelcomeContent.Loaded += OnWelcomeLoaded;
    }

    private void OnWelcomeLoaded(object sender, RoutedEventArgs e)
    {
        WelcomeContent.Loaded -= OnWelcomeLoaded;
        if (_session.IsWelcomeVisible)
        {
            Motion.FadeIn(WelcomeContent, 0, 200);
            Motion.Move(WelcomeContent, Vector3.Zero, 200, new(0, 6, 0));
        }
    }

    private void OnWelcomeIconEntered(object sender, PointerRoutedEventArgs e) => Motion.Scale(WelcomeIcon, 1.05f, 140);

    private void OnWelcomeIconExited(object sender, PointerRoutedEventArgs e) => Motion.Scale(WelcomeIcon, 1, 140);

    private void OnAnimationsEnabledChanged(UISettings sender, object args) =>
        DispatchToUi(() => SetMotionEnabled(sender.AnimationsEnabled));

    private void SetMotionEnabled(bool enabled)
    {
        Motion.Enabled = enabled;
        if (!enabled)
        {
            foreach (var (element, motion) in _surfaceMotions.ToArray())
            {
                ShowSurface(element, motion.Show, instant: true);
            }
        }

        SyncLivePulse();
    }

    private void StopMotion()
    {
        Motion.Settings.AnimationsEnabledChanged -= OnAnimationsEnabledChanged;
        WelcomeContent.Loaded -= OnWelcomeLoaded;
        foreach (var (element, motion) in _surfaceMotions)
        {
            element.StopAnimation(motion.Group);
        }

        _surfaceMotions.Clear();
        SyncLivePulse();
    }

    private void SyncLivePulse()
    {
        var pulse = !_closing && Motion.Enabled && _windowActive && _hudVisible
            && RoomHeader.Visibility == Visibility.Visible && _session.IsLiveDotPulsing;
        if (pulse && _livePulse is null)
        {
            _livePulse = Motion.Pulse(LiveHalo);
        }
        else if (!pulse && _livePulse is not null)
        {
            LiveHalo.StopAnimation(_livePulse);
            _livePulse = null;
            LiveHalo.Opacity = 0;
            LiveHalo.Scale = Vector3.One;
        }
    }

    // Layout is committed once per edge. A reversal replaces both animations on the
    // compositor, which starts from the interpolated values without a round trip.
    private void ShowSurface(FrameworkElement element, bool show, int enter = 150, int exit = 120,
        float y = 0, float x = 0, bool instant = false)
    {
        var running = _surfaceMotions.GetValueOrDefault(element);
        var visible = element.Visibility == Visibility.Visible;
        if (running is null ? visible == show : running.Show == show && !instant)
        {
            return;
        }

        if (instant || !Motion.Enabled || !RootGrid.IsLoaded || _closing)
        {
            if (_surfaceMotions.Remove(element, out var previous))
            {
                element.StopAnimation(previous.Group);
            }

            FinishSurface(element, show);
            return;
        }

        if (show)
        {
            element.Visibility = Visibility.Visible;
        }

        var compositor = Compositor;
        var duration = TimeSpan.FromMilliseconds(show ? enter : exit);
        var ease = show ? Motion.EaseOut(compositor)
            : compositor.CreateCubicBezierEasingFunction(new(0.4f, 0), Vector2.One);
        var group = compositor.CreateAnimationGroup();
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.Target = nameof(UIElement.Opacity);
        fade.Duration = duration;
        fade.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;
        if (!visible)
        {
            fade.InsertKeyFrame(0, 0);
        }

        fade.InsertKeyFrame(1, show ? 1 : 0, ease);
        group.Add(fade);
        if (x != 0 || y != 0)
        {
            var offset = compositor.CreateVector3KeyFrameAnimation();
            offset.Target = nameof(UIElement.Translation);
            offset.Duration = duration;
            offset.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;
            if (!visible)
            {
                offset.InsertKeyFrame(0, new Vector3(x, y, 0));
            }

            offset.InsertKeyFrame(1, show ? Vector3.Zero : new Vector3(x, y, 0), ease);
            group.Add(offset);
        }

        var motion = new SurfaceMotion(show, group);
        _surfaceMotions[element] = motion;
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += (_, _) =>
        {
            // A replaced batch can complete after a mode switch, another toast, or shutdown.
            if (!_closing && ReferenceEquals(_surfaceMotions.GetValueOrDefault(element), motion))
            {
                _surfaceMotions.Remove(element);
                FinishSurface(element, show);
            }
        };
        element.StartAnimation(group);
        batch.End();
    }

    private void FinishSurface(FrameworkElement element, bool show)
    {
        element.Opacity = show ? 1 : 0;
        element.Translation = Vector3.Zero;
        element.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show && element == SidebarGrid)
        {
            UpdateSidebarWidth(RootGrid.ActualWidth);
        }
    }

    private void SetHudVisible(bool visible, bool instant = false)
    {
        if (!instant && visible == _hudVisible)
        {
            return;
        }

        _hudVisible = visible;
        var mini = _windowMode == AppWindowMode.Mini;
        var dock = mini ? MiniDock : BottomDock;
        TopBar.IsHitTestVisible = dock.IsHitTestVisible = visible;
        ShowSurface(TopBar, visible, 140, 220, y: -5, instant: instant);
        ShowSurface(dock, visible, 140, 220, y: mini ? 4 : 6, instant: instant);
        SyncLivePulse();
    }

    private void ShowUnreadPill(bool show, bool instant = false)
    {
        LatestPillButton.IsHitTestVisible = show;
        ShowSurface(LatestPillButton, show, 160, 120, y: 6, instant: instant || _sidebarHidden);
    }

    private static void SyncGlyph(FontIcon icon, string glyph)
    {
        if (icon.Glyph != glyph)
        {
            icon.Glyph = glyph;
            Motion.FadeIn(icon, 0.35f);
            Motion.Scale(icon, 1, 140, 0.88f);
        }
    }
}
