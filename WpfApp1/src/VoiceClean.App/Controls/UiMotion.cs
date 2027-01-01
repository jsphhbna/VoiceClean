using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace VoiceClean.App.Controls;

/// <summary>
/// GPU-composited hardware UI animation helpers safe on Intel UHD 620 during games + calls:
/// - Animates ONLY RenderTransform (TranslateTransform, ScaleTransform, RotateTransform), Opacity,
///   and unfrozen per-instance SolidColorBrush.Color.
/// - Always uses HandoffBehavior.SnapshotAndReplace so rapid clicks never desync or freeze state.
/// - Snaps immediately to true state whenever UI Animations are disabled or ClientAreaAnimation is off.
/// </summary>
public static class UiMotion
{
    private static readonly CubicEase EaseOut = Freeze(new CubicEase { EasingMode = EasingMode.EaseOut });
    private static readonly SineEase EaseInOutSine = Freeze(new SineEase { EasingMode = EasingMode.EaseInOut });

    private static readonly Color TrackOffColor = Color.FromRgb(0x25, 0x2C, 0x38);
    private static readonly Color TrackOnColor = Color.FromRgb(0x14, 0xE3, 0xC2);
    private static readonly Color TrackBorderOffColor = Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF);
    private static readonly Color ThumbOffColor = Color.FromRgb(0xDC, 0xE2, 0xEC);
    private static readonly Color ThumbOnColor = Color.FromRgb(0x06, 0x14, 0x12);

    private static bool _animationsEnabled = true;

    public static bool AnimationsEnabled
    {
        get => _animationsEnabled;
        set
        {
            if (_animationsEnabled == value)
            {
                return;
            }

            _animationsEnabled = value;
            AnimationsEnabledChanged?.Invoke();
        }
    }

    public static bool ShouldAnimate => _animationsEnabled && SystemParameters.ClientAreaAnimation;

    public static event Action? AnimationsEnabledChanged;

    // -------------------------------------------------------------------------
    // ToggleSwitch Behavior (sliding thumb + track color + hover/press scale)
    // -------------------------------------------------------------------------
    public static readonly DependencyProperty EnableToggleAnimationProperty =
        DependencyProperty.RegisterAttached(
            "EnableToggleAnimation",
            typeof(bool),
            typeof(UiMotion),
            new PropertyMetadata(false, OnEnableToggleAnimationChanged));

    public static bool GetEnableToggleAnimation(DependencyObject obj) => (bool)obj.GetValue(EnableToggleAnimationProperty);
    public static void SetEnableToggleAnimation(DependencyObject obj, bool value) => obj.SetValue(EnableToggleAnimationProperty, value);

    private static void OnEnableToggleAnimationChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ToggleButton toggle)
        {
            return;
        }

        if ((bool)e.NewValue)
        {
            toggle.Loaded += Toggle_Loaded;
            toggle.Unloaded += Toggle_Unloaded;
            toggle.Checked += Toggle_StateChanged;
            toggle.Unchecked += Toggle_StateChanged;
            toggle.MouseEnter += Toggle_HoverChanged;
            toggle.MouseLeave += Toggle_HoverChanged;
            toggle.PreviewMouseLeftButtonDown += Toggle_PressDown;
            toggle.PreviewMouseLeftButtonUp += Toggle_PressUp;
        }
        else
        {
            toggle.Loaded -= Toggle_Loaded;
            toggle.Unloaded -= Toggle_Unloaded;
            toggle.Checked -= Toggle_StateChanged;
            toggle.Unchecked -= Toggle_StateChanged;
            toggle.MouseEnter -= Toggle_HoverChanged;
            toggle.MouseLeave -= Toggle_HoverChanged;
            toggle.PreviewMouseLeftButtonDown -= Toggle_PressDown;
            toggle.PreviewMouseLeftButtonUp -= Toggle_PressUp;
        }
    }

    private static readonly Dictionary<ToggleButton, Action> ActiveToggleSyncs = [];

    private static void Toggle_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton toggle)
        {
            return;
        }

        Action sync = () => ApplyToggleVisual(toggle, animate: false);
        ActiveToggleSyncs[toggle] = sync;
        AnimationsEnabledChanged += sync;
        ApplyToggleVisual(toggle, animate: false);
    }

    private static void Toggle_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton toggle)
        {
            return;
        }

        if (ActiveToggleSyncs.Remove(toggle, out var sync))
        {
            AnimationsEnabledChanged -= sync;
        }
    }

    private static void Toggle_StateChanged(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton toggle)
        {
            ApplyToggleVisual(toggle, animate: ShouldAnimate);
        }
    }

    private static void Toggle_HoverChanged(object sender, MouseEventArgs e)
    {
        if (sender is ToggleButton toggle)
        {
            var scale = toggle.IsMouseOver ? 1.06 : 1.0;
            AnimateToggleThumbScale(toggle, scale, animate: ShouldAnimate);
        }
    }

    private static void Toggle_PressDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is ToggleButton toggle)
        {
            AnimateToggleThumbScale(toggle, 0.92, animate: ShouldAnimate);
        }
    }

    private static void Toggle_PressUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is ToggleButton toggle)
        {
            AnimateToggleThumbScale(toggle, toggle.IsMouseOver ? 1.06 : 1.0, animate: ShouldAnimate);
        }
    }

    private static void ApplyToggleVisual(ToggleButton toggle, bool animate)
    {
        if (toggle.Template?.FindName("Track", toggle) is not Border track
            || toggle.Template.FindName("Thumb", toggle) is not Ellipse thumb)
        {
            return;
        }

        var isOn = toggle.IsChecked == true;
        var targetX = isOn ? 16.0 : 0.0;
        var targetTrack = isOn ? TrackOnColor : TrackOffColor;
        var targetBorder = isOn ? TrackOnColor : TrackBorderOffColor;
        var targetThumb = isOn ? ThumbOnColor : ThumbOffColor;

        var tx = EnsureThumbTranslate(thumb);
        var trackBg = EnsureMutableBrush(track.Background, b => track.Background = b, TrackOffColor);
        var trackBd = EnsureMutableBrush(track.BorderBrush, b => track.BorderBrush = b, TrackBorderOffColor);
        var thumbFill = EnsureMutableBrush(thumb.Fill, b => thumb.Fill = b, ThumbOffColor);

        if (!animate)
        {
            tx.BeginAnimation(TranslateTransform.XProperty, null);
            tx.X = targetX;
            trackBg.BeginAnimation(SolidColorBrush.ColorProperty, null);
            trackBg.Color = targetTrack;
            trackBd.BeginAnimation(SolidColorBrush.ColorProperty, null);
            trackBd.Color = targetBorder;
            thumbFill.BeginAnimation(SolidColorBrush.ColorProperty, null);
            thumbFill.Color = targetThumb;
            return;
        }

        var dur = TimeSpan.FromMilliseconds(160);
        tx.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(targetX, dur) { EasingFunction = EaseOut }, HandoffBehavior.SnapshotAndReplace);
        trackBg.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(targetTrack, dur) { EasingFunction = EaseOut }, HandoffBehavior.SnapshotAndReplace);
        trackBd.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(targetBorder, dur) { EasingFunction = EaseOut }, HandoffBehavior.SnapshotAndReplace);
        thumbFill.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(targetThumb, dur) { EasingFunction = EaseOut }, HandoffBehavior.SnapshotAndReplace);
    }

    private static void AnimateToggleThumbScale(ToggleButton toggle, double scale, bool animate)
    {
        if (toggle.Template?.FindName("Thumb", toggle) is not Ellipse thumb)
        {
            return;
        }

        var sc = EnsureThumbScale(thumb);
        if (!animate)
        {
            sc.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            sc.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            sc.ScaleX = scale;
            sc.ScaleY = scale;
            return;
        }

        var dur = TimeSpan.FromMilliseconds(100);
        sc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(scale, dur) { EasingFunction = EaseOut }, HandoffBehavior.SnapshotAndReplace);
        sc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(scale, dur) { EasingFunction = EaseOut }, HandoffBehavior.SnapshotAndReplace);
    }

    // -------------------------------------------------------------------------
    // PressScale Behavior (tactile 0.95 / 0.97 press feedback)
    // -------------------------------------------------------------------------
    public static readonly DependencyProperty PressScaleProperty =
        DependencyProperty.RegisterAttached(
            "PressScale",
            typeof(double),
            typeof(UiMotion),
            new PropertyMetadata(1.0, OnPressScaleChanged));

    public static double GetPressScale(DependencyObject obj) => (double)obj.GetValue(PressScaleProperty);
    public static void SetPressScale(DependencyObject obj, double value) => obj.SetValue(PressScaleProperty, value);

    private static void OnPressScaleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement el)
        {
            return;
        }

        var val = (double)e.NewValue;
        el.PreviewMouseLeftButtonDown -= Press_Down;
        el.PreviewMouseLeftButtonUp -= Press_Up;
        el.MouseLeave -= Press_Up;
        if (val < 0.999)
        {
            el.PreviewMouseLeftButtonDown += Press_Down;
            el.PreviewMouseLeftButtonUp += Press_Up;
            el.MouseLeave += Press_Up;
        }
    }

    private static void Press_Down(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement el)
        {
            AnimateElementScale(el, GetPressScale(el), 90);
        }
    }

    private static void Press_Up(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement el)
        {
            AnimateElementScale(el, 1.0, 120);
        }
    }

    public static void AnimateElementScale(FrameworkElement el, double scale, double durationMs)
    {
        var sc = EnsureSingleScale(el);
        if (!ShouldAnimate)
        {
            sc.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            sc.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            sc.ScaleX = scale;
            sc.ScaleY = scale;
            return;
        }

        var dur = TimeSpan.FromMilliseconds(durationMs);
        sc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(scale, dur) { EasingFunction = EaseOut }, HandoffBehavior.SnapshotAndReplace);
        sc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(scale, dur) { EasingFunction = EaseOut }, HandoffBehavior.SnapshotAndReplace);
    }

    // -------------------------------------------------------------------------
    // Slider Thumb Hover/Drag Scale (1.0 -> 1.18, 120 ms)
    // -------------------------------------------------------------------------
    public static readonly DependencyProperty EnableSliderThumbAnimationProperty =
        DependencyProperty.RegisterAttached(
            "EnableSliderThumbAnimation",
            typeof(bool),
            typeof(UiMotion),
            new PropertyMetadata(false, OnEnableSliderThumbAnimationChanged));

    public static bool GetEnableSliderThumbAnimation(DependencyObject obj) => (bool)obj.GetValue(EnableSliderThumbAnimationProperty);
    public static void SetEnableSliderThumbAnimation(DependencyObject obj, bool value) => obj.SetValue(EnableSliderThumbAnimationProperty, value);

    private static void OnEnableSliderThumbAnimationChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Thumb thumb)
        {
            return;
        }

        thumb.MouseEnter -= Thumb_ScaleUpdate;
        thumb.MouseLeave -= Thumb_ScaleUpdate;
        thumb.DragStarted -= Thumb_DragStarted;
        thumb.DragCompleted -= Thumb_DragCompleted;
        if ((bool)e.NewValue)
        {
            thumb.MouseEnter += Thumb_ScaleUpdate;
            thumb.MouseLeave += Thumb_ScaleUpdate;
            thumb.DragStarted += Thumb_DragStarted;
            thumb.DragCompleted += Thumb_DragCompleted;
        }
    }

    private static void Thumb_ScaleUpdate(object sender, MouseEventArgs e)
    {
        if (sender is Thumb t)
        {
            AnimateElementScale(t, (t.IsMouseOver || t.IsDragging) ? 1.18 : 1.0, 120);
        }
    }

    private static void Thumb_DragStarted(object sender, DragStartedEventArgs e)
    {
        if (sender is Thumb t)
        {
            AnimateElementScale(t, 1.18, 100);
        }
    }

    private static void Thumb_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (sender is Thumb t)
        {
            AnimateElementScale(t, t.IsMouseOver ? 1.18 : 1.0, 120);
        }
    }

    // -------------------------------------------------------------------------
    // Direct Animation Helpers for MainWindow (pills, pulse, glow, popovers, readouts)
    // -------------------------------------------------------------------------
    public static void AnimateGearAngle(FrameworkElement gear, double angleDeg)
    {
        if (gear.RenderTransform is not RotateTransform rt || rt.IsFrozen)
        {
            rt = new RotateTransform(0);
            gear.RenderTransformOrigin = new Point(0.5, 0.5);
            gear.RenderTransform = rt;
        }

        if (!ShouldAnimate)
        {
            rt.BeginAnimation(RotateTransform.AngleProperty, null);
            rt.Angle = angleDeg;
            return;
        }

        rt.BeginAnimation(
            RotateTransform.AngleProperty,
            new DoubleAnimation(angleDeg, TimeSpan.FromMilliseconds(200)) { EasingFunction = EaseOut },
            HandoffBehavior.SnapshotAndReplace);
    }

    public static void SlidePill(Border pill, double targetX, double targetWidth, bool animate)
    {
        if (targetWidth > 0 && (double.IsNaN(pill.Width) || Math.Abs(pill.Width - targetWidth) > 0.5))
        {
            pill.Width = targetWidth;
        }

        var tx = EnsureTranslate(pill);
        if (!animate || !ShouldAnimate)
        {
            tx.BeginAnimation(TranslateTransform.XProperty, null);
            tx.X = targetX;
            return;
        }

        tx.BeginAnimation(
            TranslateTransform.XProperty,
            new DoubleAnimation(targetX, TimeSpan.FromMilliseconds(190)) { EasingFunction = EaseOut },
            HandoffBehavior.SnapshotAndReplace);
    }

    public static void AnimatePopoverEnter(FrameworkElement content)
    {
        var tx = EnsureTranslate(content);
        if (!ShouldAnimate)
        {
            content.BeginAnimation(UIElement.OpacityProperty, null);
            content.Opacity = 1.0;
            tx.BeginAnimation(TranslateTransform.YProperty, null);
            tx.Y = 0.0;
            return;
        }

        content.BeginAnimation(
            UIElement.OpacityProperty,
            new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(160)) { EasingFunction = EaseOut },
            HandoffBehavior.SnapshotAndReplace);
        tx.BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(-6.0, 0.0, TimeSpan.FromMilliseconds(160)) { EasingFunction = EaseOut },
            HandoffBehavior.SnapshotAndReplace);
    }

    public static void AnimateOpacity(FrameworkElement element, double from, double to, double durationMs)
    {
        if (!ShouldAnimate)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = to;
            return;
        }

        element.BeginAnimation(
            UIElement.OpacityProperty,
            new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(durationMs)) { EasingFunction = EaseOut },
            HandoffBehavior.SnapshotAndReplace);
    }

    public static void AnimateTextColor(TextBlock block, Color targetColor, double durationMs = 180)
    {
        var brush = EnsureMutableBrush(block.Foreground, b => block.Foreground = b, targetColor);
        if (!ShouldAnimate)
        {
            brush.BeginAnimation(SolidColorBrush.ColorProperty, null);
            brush.Color = targetColor;
            return;
        }

        brush.BeginAnimation(
            SolidColorBrush.ColorProperty,
            new ColorAnimation(targetColor, TimeSpan.FromMilliseconds(durationMs)) { EasingFunction = EaseOut },
            HandoffBehavior.SnapshotAndReplace);
    }

    public static void TriggerPowerPulse(Border pulseRing)
    {
        var sc = EnsureSingleScale(pulseRing);
        if (!ShouldAnimate)
        {
            pulseRing.BeginAnimation(UIElement.OpacityProperty, null);
            pulseRing.Opacity = 0.0;
            sc.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            sc.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            sc.ScaleX = 1.0;
            sc.ScaleY = 1.0;
            return;
        }

        var dur = TimeSpan.FromMilliseconds(420);
        sc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, 1.48, dur) { EasingFunction = EaseOut }, HandoffBehavior.SnapshotAndReplace);
        sc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, 1.48, dur) { EasingFunction = EaseOut }, HandoffBehavior.SnapshotAndReplace);
        pulseRing.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.55, 0.0, dur) { EasingFunction = EaseOut }, HandoffBehavior.SnapshotAndReplace);
    }

    public static void SetAmbientGlow(Border glow, bool shouldRun)
    {
        if (!shouldRun || !ShouldAnimate)
        {
            glow.BeginAnimation(UIElement.OpacityProperty, null);
            glow.Opacity = 0.0;
            return;
        }

        var pulse = new DoubleAnimation(0.10, 0.34, TimeSpan.FromSeconds(1.8))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = EaseInOutSine,
        };
        glow.BeginAnimation(UIElement.OpacityProperty, pulse, HandoffBehavior.SnapshotAndReplace);
    }

    public static void TriggerPresetFlash(Border sweep)
    {
        if (!ShouldAnimate)
        {
            sweep.BeginAnimation(UIElement.OpacityProperty, null);
            sweep.Opacity = 0.0;
            return;
        }

        var kf = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(280) };
        kf.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        kf.KeyFrames.Add(new EasingDoubleKeyFrame(0.14, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(95)), EaseOut));
        kf.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(280)), EaseOut));
        sweep.BeginAnimation(UIElement.OpacityProperty, kf, HandoffBehavior.SnapshotAndReplace);
    }

    private static ScaleTransform EnsureSingleScale(FrameworkElement el)
    {
        if (el.RenderTransform is ScaleTransform sc && !sc.IsFrozen)
        {
            return sc;
        }

        sc = new ScaleTransform(1.0, 1.0);
        el.RenderTransformOrigin = new Point(0.5, 0.5);
        el.RenderTransform = sc;
        return sc;
    }

    private static TranslateTransform EnsureTranslate(FrameworkElement el)
    {
        if (el.RenderTransform is TranslateTransform tx && !tx.IsFrozen)
        {
            return tx;
        }

        tx = new TranslateTransform(0.0, 0.0);
        el.RenderTransform = tx;
        return tx;
    }

    private static TransformGroup EnsureThumbGroup(FrameworkElement el)
    {
        if (el.RenderTransform is TransformGroup tg && tg.Children.Count == 2 && tg.Children[0] is ScaleTransform && tg.Children[1] is TranslateTransform && !tg.IsFrozen)
        {
            return tg;
        }

        var group = new TransformGroup();
        group.Children.Add(new ScaleTransform(1.0, 1.0));
        group.Children.Add(new TranslateTransform(0.0, 0.0));
        el.RenderTransformOrigin = new Point(0.5, 0.5);
        el.RenderTransform = group;
        return group;
    }

    private static ScaleTransform EnsureThumbScale(FrameworkElement el) => (ScaleTransform)EnsureThumbGroup(el).Children[0];

    private static TranslateTransform EnsureThumbTranslate(FrameworkElement el) => (TranslateTransform)EnsureThumbGroup(el).Children[1];

    private static SolidColorBrush EnsureMutableBrush(Brush? current, Action<SolidColorBrush> setter, Color fallback)
    {
        if (current is SolidColorBrush scb && !scb.IsFrozen)
        {
            return scb;
        }

        var color = current is SolidColorBrush frozen ? frozen.Color : fallback;
        var mutable = new SolidColorBrush(color);
        setter(mutable);
        return mutable;
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
