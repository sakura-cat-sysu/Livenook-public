using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI.ViewManagement;

namespace Livenook.App;

// Short, compositor-owned feedback. The input control and its hit area never scale.
public sealed class Motion : DependencyObject
{
    internal static readonly UISettings Settings = new();
    internal static bool Enabled { get; set; } = Settings.AnimationsEnabled;

    public static readonly DependencyProperty PressedScaleProperty = DependencyProperty.RegisterAttached(
        "PressedScale", typeof(double), typeof(Motion), new PropertyMetadata(1.0, OnPressedScaleChanged));

    public static double GetPressedScale(DependencyObject element) => (double)element.GetValue(PressedScaleProperty);

    public static void SetPressedScale(DependencyObject element, double value) =>
        element.SetValue(PressedScaleProperty, value);

    private static readonly DependencyProperty PressTokenProperty = DependencyProperty.RegisterAttached(
        "PressToken", typeof(long), typeof(Motion), new PropertyMetadata(0L));

    private static void OnPressedScaleChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var button = (Button)sender;
        if ((double)args.NewValue == 1)
        {
            button.UnregisterPropertyChangedCallback(Button.IsPressedProperty, (long)button.GetValue(PressTokenProperty));
            button.ClearValue(PressTokenProperty);
        }
        else if ((double)args.OldValue == 1)
        {
            var token = button.RegisterPropertyChangedCallback(Button.IsPressedProperty, OnPressedChanged);
            button.SetValue(PressTokenProperty, token);
        }
    }

    private static void OnPressedChanged(DependencyObject sender, DependencyProperty property)
    {
        var button = (Button)sender;
        if (VisualTreeHelper.GetChildrenCount(button) != 0
            && VisualTreeHelper.GetChild(button, 0) is FrameworkElement root
            && root.FindName("Label") is FrameworkElement label)
        {
            Scale(label, button.IsPressed ? (float)GetPressedScale(button) : 1, button.IsPressed ? 70 : 140);
        }
    }

    internal static CubicBezierEasingFunction EaseOut(Compositor compositor) =>
        compositor.CreateCubicBezierEasingFunction(new(0.22f, 1), new(0.36f, 1));

    internal static void Scale(FrameworkElement element, float scale, int milliseconds, float? from = null)
    {
        if (!Enabled || !element.IsLoaded)
        {
            element.Scale = Vector3.One;
            return;
        }

        element.CenterPoint = new Vector3(element.ActualSize / 2, 0);
        var compositor = CompositionTarget.GetCompositorForCurrentThread();
        var animation = compositor.CreateVector3KeyFrameAnimation();
        animation.Target = nameof(UIElement.Scale);
        animation.Duration = TimeSpan.FromMilliseconds(milliseconds);
        if (from is float start)
        {
            animation.InsertKeyFrame(0, new(start, start, 1));
        }

        animation.InsertKeyFrame(1, new(scale, scale, 1), EaseOut(compositor));
        element.StartAnimation(animation);
    }

    internal static void FadeIn(FrameworkElement element, float from = 0, int milliseconds = 120)
    {
        if (!Enabled || !element.IsLoaded)
        {
            return;
        }

        var compositor = CompositionTarget.GetCompositorForCurrentThread();
        var animation = compositor.CreateScalarKeyFrameAnimation();
        animation.Target = nameof(UIElement.Opacity);
        animation.Duration = TimeSpan.FromMilliseconds(milliseconds);
        animation.InsertKeyFrame(0, from);
        animation.InsertKeyFrame(1, 1, EaseOut(compositor));
        element.StartAnimation(animation);
    }

    internal static void Rotate(FrameworkElement element)
    {
        if (!Enabled || !element.IsLoaded)
        {
            return;
        }

        element.CenterPoint = new Vector3(element.ActualSize / 2, 0);
        var compositor = CompositionTarget.GetCompositorForCurrentThread();
        var animation = compositor.CreateScalarKeyFrameAnimation();
        animation.Target = nameof(UIElement.Rotation);
        animation.Duration = TimeSpan.FromMilliseconds(420);
        animation.InsertKeyFrame(0, -360);
        animation.InsertKeyFrame(1, 0, EaseOut(compositor));
        element.StartAnimation(animation);
    }

    internal static void Move(FrameworkElement element, Vector3 destination, int milliseconds, Vector3? from = null)
    {
        if (!Enabled || !element.IsLoaded || milliseconds == 0)
        {
            element.Translation = destination;
            return;
        }

        var compositor = CompositionTarget.GetCompositorForCurrentThread();
        var animation = compositor.CreateVector3KeyFrameAnimation();
        animation.Target = nameof(UIElement.Translation);
        animation.Duration = TimeSpan.FromMilliseconds(milliseconds);
        if (from is Vector3 start)
        {
            animation.InsertKeyFrame(0, start);
        }

        animation.InsertKeyFrame(1, destination, EaseOut(compositor));
        element.StartAnimation(animation);
    }

    // Always animate a private copy. Palette brushes are shared across unrelated controls.
    internal static SolidColorBrush Tint(Brush? current, SolidColorBrush target)
    {
        if (!Enabled || current is not SolidColorBrush previous || previous.Color == target.Color)
        {
            return target;
        }

        var brush = new SolidColorBrush(target.Color);
        var color = new ColorAnimation
        {
            From = previous.Color,
            To = target.Color,
            Duration = TimeSpan.FromMilliseconds(120),
            FillBehavior = FillBehavior.Stop,
        };
        Storyboard.SetTarget(color, brush);
        Storyboard.SetTargetProperty(color, "Color");
        var storyboard = new Storyboard();
        storyboard.Children.Add(color);
        storyboard.Begin();
        return brush;
    }

    internal static CompositionAnimationGroup Pulse(FrameworkElement halo)
    {
        halo.CenterPoint = new Vector3(4, 4, 0);
        var compositor = CompositionTarget.GetCompositorForCurrentThread();
        var easing = EaseOut(compositor);
        var grow = compositor.CreateVector3KeyFrameAnimation();
        grow.Target = nameof(UIElement.Scale);
        grow.Duration = TimeSpan.FromMilliseconds(1900);
        grow.IterationBehavior = AnimationIterationBehavior.Forever;
        grow.InsertKeyFrame(0, Vector3.One);
        grow.InsertKeyFrame(1, new(2, 2, 1), easing);
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.Target = nameof(UIElement.Opacity);
        fade.Duration = grow.Duration;
        fade.IterationBehavior = AnimationIterationBehavior.Forever;
        fade.InsertKeyFrame(0, 0.45f);
        fade.InsertKeyFrame(1, 0, easing);
        var group = compositor.CreateAnimationGroup();
        group.Add(grow);
        group.Add(fade);
        halo.StartAnimation(group);
        return group;
    }
}
