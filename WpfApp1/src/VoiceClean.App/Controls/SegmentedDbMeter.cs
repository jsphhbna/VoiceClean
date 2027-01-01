using System.Windows;
using System.Windows.Media;

namespace VoiceClean.App.Controls;

/// <summary>
/// Lightweight hardware-accelerated segmented dB peak meter rendered via DrawingContext.
/// Zero visual-tree segment churn, zero DropShadowEffect blur, frozen brushes.
/// Scale maps [0..1] linearly across [-60 dB .. 0 dB]:
///   - Below -6 dB (0.90): Mint/Teal (or Slate for raw reference)
///   - -6 dB to -1.5 dB (0.90..0.975): Amber warning zone
///   - >= -1.5 dB (0.975..1.0): Coral red limiter zone
/// Driven by AdvanceBallistics(dt) from MainWindow's existing 40 ms timer so peak-hold ticks
/// always decay smoothly all the way to silence even when Value stays at 0.0 (-∞ dB).
/// </summary>
public sealed class SegmentedDbMeter : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value),
        typeof(double),
        typeof(SegmentedDbMeter),
        new FrameworkPropertyMetadata(0.0, OnValueChanged));

    public static readonly DependencyProperty SegmentCountProperty = DependencyProperty.Register(
        nameof(SegmentCount),
        typeof(int),
        typeof(SegmentedDbMeter),
        new FrameworkPropertyMetadata(32, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsRawStyleProperty = DependencyProperty.Register(
        nameof(IsRawStyle),
        typeof(bool),
        typeof(SegmentedDbMeter),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Brush UnlitBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF)));
    private static readonly Brush MintLowBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x0D, 0x94, 0x88)));
    private static readonly Brush MintBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x14, 0xE3, 0xC2)));
    private static readonly Brush RawLowBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x47, 0x55, 0x69)));
    private static readonly Brush RawHighBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8)));
    private static readonly Brush AmberBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B)));
    private static readonly Brush RedBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)));
    private static readonly Brush HoldTickBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xF3, 0xF5, 0xF8)));

    private double _targetLevel;
    private double _displayLevel;
    private double _peakHold;
    private long _lastPeakTick;

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public int SegmentCount
    {
        get => (int)GetValue(SegmentCountProperty);
        set => SetValue(SegmentCountProperty, value);
    }

    public bool IsRawStyle
    {
        get => (bool)GetValue(IsRawStyleProperty);
        set => SetValue(IsRawStyleProperty, value);
    }

    private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SegmentedDbMeter meter)
        {
            var clamped = Math.Clamp((double)e.NewValue, 0.0, 1.0);
            meter._targetLevel = clamped;
            if (clamped >= meter._displayLevel)
            {
                meter._displayLevel = clamped;
                meter.InvalidateVisual();
            }

            if (clamped >= meter._peakHold && clamped > 0.0)
            {
                meter._peakHold = clamped;
                meter._lastPeakTick = Environment.TickCount64;
                meter.InvalidateVisual();
            }
        }
    }

    /// <summary>
    /// Smoothly advances bar falloff and peak-hold decay (fast attack, exponential falloff,
    /// 650 ms hold, continuous decay to 0.0 even when input stays at -∞ dB).
    /// Redraws strictly when values change.
    /// </summary>
    public void AdvanceBallistics(double dtSeconds, bool animateSmoothly)
    {
        var changed = false;
        var target = _targetLevel;

        if (!animateSmoothly)
        {
            if (Math.Abs(_displayLevel - target) > 0.0005 || Math.Abs(_peakHold - target) > 0.0005)
            {
                _displayLevel = target;
                _peakHold = target;
                InvalidateVisual();
            }

            return;
        }

        var dt = Math.Clamp(dtSeconds, 0.005, 0.25);

        if (target >= _displayLevel)
        {
            if (target - _displayLevel > 0.0005)
            {
                _displayLevel = target;
                changed = true;
            }
        }
        else
        {
            var decay = Math.Exp(-dt / 0.14); // ~140 ms smooth bar release
            var next = target + ((_displayLevel - target) * decay);
            if (next < 0.004 && target <= 0.0)
            {
                next = 0.0;
            }

            if (Math.Abs(_displayLevel - next) > 0.0005)
            {
                _displayLevel = next;
                changed = true;
            }
        }

        if (_peakHold > target)
        {
            var elapsedMs = Environment.TickCount64 - _lastPeakTick;
            if (elapsedMs > 650)
            {
                var nextHold = Math.Max(target, _peakHold - (dt * 0.55));
                if (nextHold < 0.015 && target <= 0.0)
                {
                    nextHold = 0.0;
                }

                if (Math.Abs(_peakHold - nextHold) > 0.0005)
                {
                    _peakHold = nextHold;
                    changed = true;
                }
            }
        }
        else if (target > _peakHold)
        {
            _peakHold = target;
            _lastPeakTick = Environment.TickCount64;
            changed = true;
        }

        if (changed)
        {
            InvalidateVisual();
        }
    }

    public void ResetPeaks()
    {
        _targetLevel = 0.0;
        _displayLevel = 0.0;
        _peakHold = 0.0;
        _lastPeakTick = 0;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 2 || h <= 2)
        {
            return;
        }

        var count = Math.Clamp(SegmentCount, 8, 64);
        const double gap = 2.0;
        var segW = (w - (gap * (count - 1))) / count;
        if (segW < 1.0)
        {
            segW = 1.0;
        }

        var level = Math.Clamp(_displayLevel, 0.0, 1.0);
        var litCount = (int)Math.Round(level * count);
        var raw = IsRawStyle;
        var radius = Math.Min(1.5, h * 0.25);

        for (var i = 0; i < count; i++)
        {
            var x = i * (segW + gap);
            var rect = new Rect(x, 0, segW, h);
            if (i >= litCount)
            {
                dc.DrawRoundedRectangle(UnlitBrush, null, rect, radius, radius);
                continue;
            }

            var frac = (double)(i + 1) / count;
            Brush brush;
            if (frac >= 0.975)
            {
                brush = RedBrush;
            }
            else if (frac >= 0.90)
            {
                brush = AmberBrush;
            }
            else if (raw)
            {
                brush = frac < 0.55 ? RawLowBrush : RawHighBrush;
            }
            else
            {
                brush = frac < 0.40 ? MintLowBrush : MintBrush;
            }

            dc.DrawRoundedRectangle(brush, null, rect, radius, radius);
        }

        // Peak-hold marker tick (-6 dB = 0.90 amber, -1.5 dB = 0.975 red)
        if (_peakHold > 0.02)
        {
            var holdIdx = Math.Clamp((int)Math.Ceiling(_peakHold * count) - 1, 0, count - 1);
            var hx = holdIdx * (segW + gap);
            var tickW = Math.Max(2.0, segW * 0.45);
            var holdBrush = _peakHold >= 0.975 ? RedBrush : _peakHold >= 0.90 ? AmberBrush : HoldTickBrush;
            dc.DrawRoundedRectangle(holdBrush, null, new Rect(hx + ((segW - tickW) * 0.5), 0, tickW, h), 1.0, 1.0);
        }
    }

    private static SolidColorBrush Freeze(SolidColorBrush b)
    {
        b.Freeze();
        return b;
    }
}
