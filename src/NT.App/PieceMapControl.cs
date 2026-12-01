using System.Windows;
using System.Windows.Media;

namespace NT.App;

/// <summary>
/// Renders high-DPI piece completion (0..100%) and optional swarm availability buckets for a torrent
/// inside <see cref="TorrentDetailsWindow"/> without per-frame allocations.
/// </summary>
public sealed class PieceMapControl : FrameworkElement
{
    public static readonly DependencyProperty CompletionBucketsProperty = DependencyProperty.Register(
        nameof(CompletionBuckets), typeof(IReadOnlyList<int>), typeof(PieceMapControl),
        new FrameworkPropertyMetadata(Array.Empty<int>(), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AvailabilityBucketsProperty = DependencyProperty.Register(
        nameof(AvailabilityBuckets), typeof(IReadOnlyList<int>), typeof(PieceMapControl),
        new FrameworkPropertyMetadata(Array.Empty<int>(), FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<int> CompletionBuckets
    {
        get => (IReadOnlyList<int>)GetValue(CompletionBucketsProperty);
        set => SetValue(CompletionBucketsProperty, value);
    }

    public IReadOnlyList<int> AvailabilityBuckets
    {
        get => (IReadOnlyList<int>)GetValue(AvailabilityBucketsProperty);
        set => SetValue(AvailabilityBucketsProperty, value);
    }

    public PieceMapControl()
    {
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        MinHeight = 32;
        Height = 36;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 2 || h <= 2) return;

        var surfaceBrush = ResolveBrush("CanvasBrush", Brushes.Transparent);
        var borderBrush = ResolveBrush("BorderBrush", Brushes.Gray);
        var accentBrush = ResolveBrush("AccentBrush", Brushes.DodgerBlue);
        var successBrush = ResolveBrush("SuccessBrush", Brushes.SeaGreen);

        var bgPen = new Pen(borderBrush, 1.0);
        var mainRect = new Rect(0.5, 0.5, Math.Max(1, w - 1), Math.Max(1, h - 1));
        dc.DrawRoundedRectangle(surfaceBrush, bgPen, mainRect, 4, 4);

        var comp = CompletionBuckets;
        var avail = AvailabilityBuckets;
        bool hasAvail = avail is { Count: > 0 };
        double topHeight = hasAvail ? Math.Max(10, Math.Floor((h - 8) * 0.62)) : Math.Max(12, h - 6);

        if (comp is { Count: > 0 })
        {
            double innerW = Math.Max(1, w - 6);
            double step = innerW / comp.Count;
            double barW = Math.Max(1.0, step - (comp.Count <= 80 ? 1.0 : 0.25));
            for (int i = 0; i < comp.Count; i++)
            {
                int pct = Math.Clamp(comp[i], 0, 100);
                if (pct <= 0) continue;
                var brush = pct >= 100 ? successBrush : accentBrush;
                double opacity = pct >= 100 ? 1.0 : 0.35 + 0.65 * (pct / 100.0);
                if (opacity < 0.99 && brush is SolidColorBrush scb)
                {
                    var semi = new SolidColorBrush(Color.FromArgb((byte)(opacity * 255), scb.Color.R, scb.Color.G, scb.Color.B));
                    semi.Freeze();
                    dc.DrawRectangle(semi, null, new Rect(3 + i * step, 3, barW, topHeight));
                }
                else
                {
                    dc.DrawRectangle(brush, null, new Rect(3 + i * step, 3, barW, topHeight));
                }
            }
        }

        if (hasAvail)
        {
            int maxPeer = 1;
            for (int i = 0; i < avail!.Count; i++)
                if (avail[i] > maxPeer) maxPeer = avail[i];

            double innerW = Math.Max(1, w - 6);
            double step = innerW / avail.Count;
            double barW = Math.Max(1.0, step - (avail.Count <= 80 ? 1.0 : 0.25));
            double y = 3 + topHeight + 2;
            double barH = Math.Max(4, h - y - 3);
            Color baseColor = accentBrush is SolidColorBrush sb ? sb.Color : Colors.DodgerBlue;
            for (int i = 0; i < avail.Count; i++)
            {
                if (avail[i] <= 0) continue;
                double ratio = Math.Clamp((double)avail[i] / maxPeer, 0.2, 1.0);
                var b = new SolidColorBrush(Color.FromArgb((byte)(ratio * 220), baseColor.R, baseColor.G, baseColor.B));
                b.Freeze();
                dc.DrawRectangle(b, null, new Rect(3 + i * step, y, barW, barH));
            }
        }
    }

    private static Brush ResolveBrush(string key, Brush fallback)
    {
        if (Application.Current?.TryFindResource(key) is Brush b) return b;
        return fallback;
    }
}
