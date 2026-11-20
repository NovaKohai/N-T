using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media.Animation;

namespace NT.App;

/// <summary>
/// Attached property to smoothly animate WPF ProgressBar values over time using a shared frozen QuadraticEase.
/// Virtualization-safe: detaches running animations on Unloaded/DataContextChanged to prevent container recycling holdovers.
/// </summary>
public static class SmoothProgressBar
{
    private static readonly IEasingFunction SharedEase = CreateFrozenEase();

    private static IEasingFunction CreateFrozenEase()
    {
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }

    public static readonly DependencyProperty SmoothValueProperty =
        DependencyProperty.RegisterAttached(
            "SmoothValue",
            typeof(double),
            typeof(SmoothProgressBar),
            new PropertyMetadata(0.0, OnSmoothValueChanged));

    public static double GetSmoothValue(ProgressBar bar) => (double)bar.GetValue(SmoothValueProperty);
    public static void SetSmoothValue(ProgressBar bar, double value) => bar.SetValue(SmoothValueProperty, value);

    private static void OnSmoothValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ProgressBar bar) return;

        // Detach running animations when a virtualized container unloads or recycles
        bar.Unloaded -= OnBarUnloaded;
        bar.Unloaded += OnBarUnloaded;
        bar.DataContextChanged -= OnBarDataContextChanged;
        bar.DataContextChanged += OnBarDataContextChanged;

        double target = (double)e.NewValue;
        if (!double.IsFinite(target)) target = 0;
        target = Math.Clamp(target, bar.Minimum, bar.Maximum);

        if (bar.IsIndeterminate) return;

        double current = bar.Value;
        if (!bar.IsLoaded || Math.Abs(current - target) < 0.1 || !SystemParameters.ClientAreaAnimation)
        {
            bar.BeginAnimation(RangeBase.ValueProperty, null);
            bar.Value = target;
            return;
        }

        // FillBehavior.Stop prevents animation clock holdovers during container recycling
        bar.Value = target;
        var anim = new DoubleAnimation(current, target, TimeSpan.FromMilliseconds(250))
        {
            EasingFunction = SharedEase,
            FillBehavior = FillBehavior.Stop
        };
        bar.BeginAnimation(RangeBase.ValueProperty, anim, HandoffBehavior.SnapshotAndReplace);
    }

    private static void OnBarUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is ProgressBar bar)
            bar.BeginAnimation(RangeBase.ValueProperty, null);
    }

    private static void OnBarDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is ProgressBar bar)
        {
            bar.BeginAnimation(RangeBase.ValueProperty, null);
            bar.Value = Math.Clamp(GetSmoothValue(bar), bar.Minimum, bar.Maximum);
        }
    }
}
