using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using VoiceClean.App.Controls;
using VoiceClean.App.Services;
using VoiceClean.App.ViewModels;
using VoiceClean.Core.Dsp;
using VoiceClean.Core.State;

namespace VoiceClean.App;

public partial class MainWindow : Window
{
    private static readonly Geometry MaximizeGlyph = Geometry.Parse("M0,0 L9,0 L9,9 L0,9 Z");
    private static readonly Geometry RestoreGlyph = Geometry.Parse("M2,0 L9,0 L9,7 M0,2 L7,2 L7,9 L0,9 Z");
    private static readonly Color PowerOffBg = Color.FromRgb(0x1B, 0x21, 0x2C);
    private static readonly Color PowerOffBorder = Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF);
    private static readonly Color PowerOffGlyph = Color.FromRgb(0x9A, 0xA4, 0xB2);
    private static readonly Color MintBg = Color.FromArgb(0x1A, 0x14, 0xE3, 0xC2);
    private static readonly Color MintColor = Color.FromRgb(0x14, 0xE3, 0xC2);
    private static readonly Color AmberColor = Color.FromRgb(0xF5, 0x9E, 0x0B);
    private static readonly Color RedColor = Color.FromRgb(0xEF, 0x44, 0x44);

    private readonly MainViewModel _viewModel;
    private readonly DispatcherTimer _telemetryTimer;
    private long _lastMeterTick;

    private bool _isMiniMode;
    private int _capturingHotkeyId;
    private Button? _capturingHotkeyBtn;
    private double _savedLeft;
    private double _savedTop;
    private double _savedWidth = 960;
    private double _savedHeight = 648;
    private double _savedMinWidth = 860;
    private double _savedMinHeight = 604;
    private WindowState _savedWindowState = WindowState.Normal;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;

        _lastMeterTick = Stopwatch.GetTimestamp();

        Loaded += OnWindowLoaded;
        Closed += OnWindowClosed;
        StateChanged += OnWindowStateChanged;
        Activated += (_, _) => SyncAmbientGlow();
        Deactivated += (_, _) =>
        {
            _viewModel.SetMicHoldRaw(false);
            _viewModel.SetSpeakerHoldRaw(false);
            CancelHotkeyCapture();
            SyncAmbientGlow();
        };
        IsVisibleChanged += (_, _) =>
        {
            SyncAmbientGlow();
            SyncTelemetryTimerState();
        };

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        UiMotion.AnimationsEnabledChanged += OnAnimationsSettingChanged;

        // ~25 FPS UI telemetry timer + smooth meter ballistics (stopped completely while hidden/minimized)
        _telemetryTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(40),
        };
        _telemetryTimer.Tick += OnTelemetryTick;
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        ApplyPowerButtonVisual(animate: false);
        SyncPresetPill(animate: false);
        SyncAudioPresetPill(animate: false);
        SyncTierPill(animate: false);
        SyncInboundTierPill(animate: false);
        SyncReadoutColors(animate: false);
        SyncAmbientGlow();
        SyncTelemetryTimerState();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _telemetryTimer.Stop();
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        UiMotion.AnimationsEnabledChanged -= OnAnimationsSettingChanged;
        UiMotion.SetAmbientGlow(PowerAmbientGlow, shouldRun: false);
    }

    private void OnAnimationsSettingChanged()
    {
        Dispatcher.BeginInvoke(() =>
        {
            ApplyPowerButtonVisual(animate: false);
            SyncPresetPill(animate: false);
            SyncAudioPresetPill(animate: false);
            SyncTierPill(animate: false);
            SyncInboundTierPill(animate: false);
            SyncReadoutColors(animate: false);
            SyncAmbientGlow();
            UiMotion.AnimateGearAngle(SettingsGearIcon, SettingsPopup.IsOpen ? 45.0 : 0.0);
        });
    }

    private void SyncTelemetryTimerState()
    {
        var shouldPoll = IsVisible && WindowState != WindowState.Minimized;
        if (shouldPoll)
        {
            _lastMeterTick = Stopwatch.GetTimestamp();
            _viewModel.PollTelemetryTick();
            if (!_telemetryTimer.IsEnabled)
            {
                _telemetryTimer.Start();
            }
        }
        else if (_telemetryTimer.IsEnabled)
        {
            _telemetryTimer.Stop();
        }
    }

    private void OnTelemetryTick(object? sender, EventArgs e)
    {
        // Stop UI binding churn & meter ballistics completely while hidden in tray or minimized
        if (!IsVisible || WindowState == WindowState.Minimized)
        {
            _telemetryTimer.Stop();
            return;
        }

        _viewModel.PollTelemetryTick();

        var now = Stopwatch.GetTimestamp();
        var dt = Stopwatch.GetElapsedTime(_lastMeterTick, now).TotalSeconds;
        _lastMeterTick = now;

        var smooth = UiMotion.ShouldAnimate;
        MicRawMeterBar.AdvanceBallistics(dt, smooth);
        MicOutMeterBar.AdvanceBallistics(dt, smooth);
        InRawMeterBar.AdvanceBallistics(dt, smooth);
        InOutMeterBar.AdvanceBallistics(dt, smooth);
        if (_isMiniMode)
        {
            MiniMeterBar.AdvanceBallistics(dt, smooth);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.IsActive):
                ApplyPowerButtonVisual(animate: true);
                UiMotion.TriggerPowerPulse(PowerPulseRing);
                SyncAmbientGlow();
                if (!_viewModel.IsActive)
                {
                    MicRawMeterBar.ResetPeaks();
                    MicOutMeterBar.ResetPeaks();
                    InRawMeterBar.ResetPeaks();
                    InOutMeterBar.ResetPeaks();
                    MiniMeterBar.ResetPeaks();
                }

                break;

            case nameof(MainViewModel.IsStudioPresetActive):
            case nameof(MainViewModel.IsBtBoostPresetActive):
                SyncPresetPill(animate: true);
                break;

            case nameof(MainViewModel.IsSpeakerBoostPresetActive):
            case nameof(MainViewModel.IsCallCleanPresetActive):
                SyncAudioPresetPill(animate: true);
                break;

            case nameof(MainViewModel.IsLowCpuSelected):
            case nameof(MainViewModel.IsBalancedSelected):
            case nameof(MainViewModel.IsHighSelected):
                SyncTierPill(animate: true);
                break;

            case nameof(MainViewModel.IsInboundMatchMicSelected):
            case nameof(MainViewModel.IsInboundLowCpuSelected):
            case nameof(MainViewModel.IsInboundBalancedSelected):
            case nameof(MainViewModel.IsInboundHighSelected):
            case nameof(MainViewModel.InboundTierMode):
                SyncInboundTierPill(animate: true);
                break;

            case nameof(MainViewModel.VoiceBoostPercent):
                UiMotion.AnimateTextColor(MicBoostReadoutText, BoostColor(_viewModel.VoiceBoostPercent));
                break;

            case nameof(MainViewModel.InboundBoostLevelPercent):
                UiMotion.AnimateTextColor(InboundBoostReadoutText, BoostColor(_viewModel.InboundBoostLevelPercent));
                break;

            case nameof(MainViewModel.MicCardStatusLabel):
                UiMotion.AnimateOpacity(MicCardBadge, 0.35, 1.0, 180);
                break;

            case nameof(MainViewModel.InboundCardStatusLabel):
                UiMotion.AnimateOpacity(InboundCardBadge, 0.35, 1.0, 180);
                break;

            case nameof(MainViewModel.IsCpuOverloaded):
                if (_viewModel.IsCpuOverloaded)
                {
                    UiMotion.AnimateOpacity(HighCpuPill, 0.0, 1.0, 180);
                }

                break;

            case nameof(MainViewModel.MicConsumerText):
                UiMotion.AnimateOpacity(MicConsumerBadge, 0.55, 1.0, 180);
                break;
        }
    }

    private void SyncAmbientGlow()
    {
        var shouldRun = _viewModel.IsActive
                        && IsVisible
                        && IsActive
                        && WindowState != WindowState.Minimized
                        && !_isMiniMode
                        && UiMotion.ShouldAnimate;
        UiMotion.SetAmbientGlow(PowerAmbientGlow, shouldRun);
    }

    private void SyncReadoutColors(bool animate)
    {
        var micColor = BoostColor(_viewModel.VoiceBoostPercent);
        var inColor = BoostColor(_viewModel.InboundBoostLevelPercent);
        if (animate)
        {
            UiMotion.AnimateTextColor(MicBoostReadoutText, micColor);
            UiMotion.AnimateTextColor(InboundBoostReadoutText, inColor);
        }
        else
        {
            MicBoostReadoutText.Foreground = new SolidColorBrush(micColor);
            InboundBoostReadoutText.Foreground = new SolidColorBrush(inColor);
        }
    }

    private static Color BoostColor(double percent) => percent switch
    {
        > 85.0 => RedColor,
        >= 70.0 => AmberColor,
        _ => MintColor,
    };

    private void ApplyPowerButtonVisual(bool animate)
    {
        if (PowerButton.Template?.FindName("PowerRing", PowerButton) is not Border ring
            || PowerButton.Template.FindName("PowerGlyph", PowerButton) is not Path glyph)
        {
            return;
        }

        var active = _viewModel.IsActive;
        var bg = EnsureMutable(ring.Background, b => ring.Background = b, PowerOffBg);
        var bd = EnsureMutable(ring.BorderBrush, b => ring.BorderBrush = b, PowerOffBorder);
        var st = EnsureMutable(glyph.Stroke, b => glyph.Stroke = b, PowerOffGlyph);

        var tBg = active ? MintBg : PowerOffBg;
        var tBd = active ? MintColor : PowerOffBorder;
        var tSt = active ? MintColor : PowerOffGlyph;

        if (!animate || !UiMotion.ShouldAnimate)
        {
            bg.BeginAnimation(SolidColorBrush.ColorProperty, null);
            bd.BeginAnimation(SolidColorBrush.ColorProperty, null);
            st.BeginAnimation(SolidColorBrush.ColorProperty, null);
            bg.Color = tBg;
            bd.Color = tBd;
            st.Color = tSt;
            return;
        }

        var dur = TimeSpan.FromMilliseconds(220);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        bg.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(tBg, dur) { EasingFunction = ease }, HandoffBehavior.SnapshotAndReplace);
        bd.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(tBd, dur) { EasingFunction = ease }, HandoffBehavior.SnapshotAndReplace);
        st.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(tSt, dur) { EasingFunction = ease }, HandoffBehavior.SnapshotAndReplace);
    }

    private static SolidColorBrush EnsureMutable(Brush? current, Action<SolidColorBrush> setter, Color fallback)
    {
        if (current is SolidColorBrush scb && !scb.IsFrozen)
        {
            return scb;
        }

        var mutable = new SolidColorBrush(current is SolidColorBrush f ? f.Color : fallback);
        setter(mutable);
        return mutable;
    }

    private void SyncPresetPill(bool animate)
    {
        var w = PresetTrack.ActualWidth;
        if (w <= 4)
        {
            return;
        }

        var segW = w / 2.0;
        var idx = _viewModel.IsStudioPresetActive ? 0 : _viewModel.IsBtBoostPresetActive ? 1 : -1;
        if (idx < 0)
        {
            UiMotion.AnimateOpacity(PresetSlidePill, PresetSlidePill.Opacity, 0.0, 140);
            return;
        }

        PresetSlidePill.Height = PresetTrack.ActualHeight;
        UiMotion.SlidePill(PresetSlidePill, idx * segW, segW, animate && PresetSlidePill.Opacity > 0.05);
        UiMotion.AnimateOpacity(PresetSlidePill, PresetSlidePill.Opacity, 1.0, 140);
    }

    private void SyncAudioPresetPill(bool animate)
    {
        var w = AudioPresetTrack.ActualWidth;
        if (w <= 4)
        {
            return;
        }

        var segW = w / 2.0;
        var idx = _viewModel.IsSpeakerBoostPresetActive ? 0 : _viewModel.IsCallCleanPresetActive ? 1 : -1;
        if (idx < 0)
        {
            UiMotion.AnimateOpacity(AudioPresetSlidePill, AudioPresetSlidePill.Opacity, 0.0, 140);
            return;
        }

        AudioPresetSlidePill.Height = AudioPresetTrack.ActualHeight;
        UiMotion.SlidePill(AudioPresetSlidePill, idx * segW, segW, animate && AudioPresetSlidePill.Opacity > 0.05);
        UiMotion.AnimateOpacity(AudioPresetSlidePill, AudioPresetSlidePill.Opacity, 1.0, 140);
    }

    private void SyncTierPill(bool animate)
    {
        var w = TierTrack.ActualWidth;
        if (w <= 6)
        {
            return;
        }

        var segW = w / 3.0;
        var idx = _viewModel.IsLowCpuSelected ? 0 : _viewModel.IsHighSelected ? 2 : 1;
        TierSlidePill.Height = TierTrack.ActualHeight;
        UiMotion.SlidePill(TierSlidePill, idx * segW, segW, animate);
    }

    private void SyncInboundTierPill(bool animate)
    {
        var w = InboundTierTrack.ActualWidth;
        if (w <= 8)
        {
            return;
        }

        var segW = w / 4.0;
        var idx = _viewModel.InboundTierMode switch
        {
            VoiceClean.Core.State.InboundTierSelection.LowCpu => 1,
            VoiceClean.Core.State.InboundTierSelection.Balanced => 2,
            VoiceClean.Core.State.InboundTierSelection.High => 3,
            _ => 0,
        };
        InboundTierSlidePill.Height = InboundTierTrack.ActualHeight;
        UiMotion.SlidePill(InboundTierSlidePill, idx * segW, segW, animate);
    }

    private void PresetTrack_SizeChanged(object sender, SizeChangedEventArgs e) => SyncPresetPill(animate: false);

    private void AudioPresetTrack_SizeChanged(object sender, SizeChangedEventArgs e) => SyncAudioPresetPill(animate: false);

    private void TierTrack_SizeChanged(object sender, SizeChangedEventArgs e) => SyncTierPill(animate: false);

    private void InboundTierTrack_SizeChanged(object sender, SizeChangedEventArgs e) => SyncInboundTierPill(animate: false);

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Maximized)
        {
            WindowFrame.BorderThickness = new Thickness(0);
            WindowFrame.Padding = new Thickness(6);
            MaxRestoreGlyph.Data = RestoreGlyph;
            MaxRestoreButton.ToolTip = "Restore";
        }
        else
        {
            WindowFrame.BorderThickness = new Thickness(1);
            WindowFrame.Padding = new Thickness(0);
            MaxRestoreGlyph.Data = MaximizeGlyph;
            MaxRestoreButton.ToolTip = "Maximize";
        }

        SyncAmbientGlow();
        SyncTelemetryTimerState();
    }

    private async void MasterToggle_Click(object sender, RoutedEventArgs e) =>
        await _viewModel.ToggleMasterAsync();

    private void StudioPreset_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.ApplyStudioPreset();
        SyncPresetPill(animate: true);
        UiMotion.TriggerPresetFlash(MicPresetFlash);
    }

    private void BtBoostPreset_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.ApplyBtBoostPreset();
        SyncPresetPill(animate: true);
        UiMotion.TriggerPresetFlash(MicPresetFlash);
    }

    private void SpeakerBoostPreset_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.ApplySpeakerBoostPreset();
        SyncAudioPresetPill(animate: true);
        UiMotion.TriggerPresetFlash(SpeakerPresetFlash);
    }

    private void CallCleanPreset_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.ApplyCallCleanPreset();
        SyncAudioPresetPill(animate: true);
        UiMotion.TriggerPresetFlash(SpeakerPresetFlash);
    }

    private void DismissError_Click(object sender, RoutedEventArgs e) =>
        _viewModel.DismissRuntimeError();

    private void DismissDowngrade_Click(object sender, RoutedEventArgs e) =>
        _viewModel.DismissDowngradeNotice();

    private async void RestoreDowngrade_Click(object sender, RoutedEventArgs e) =>
        await _viewModel.RestoreDowngradedTierAsync();

    private void ResetHfpVolume_Click(object sender, RoutedEventArgs e) =>
        _viewModel.ResetHfpVolume();

    private void ResetCableVolume_Click(object sender, RoutedEventArgs e) =>
        _viewModel.ResetCableVolume();

    private void ResetRenderVolume_Click(object sender, RoutedEventArgs e) =>
        _viewModel.ResetRenderVolume();

    private void RefreshDevices_Click(object sender, RoutedEventArgs e) =>
        _viewModel.RefreshDevicesAndCables();

    private async void LaptopMicBt_Click(object sender, RoutedEventArgs e)
    {
        SettingsPopup.IsOpen = false;
        await _viewModel.ActivateLaptopMicPlusBluetoothAsync();
    }

    private void CloseAllPopovers(Popup? except = null)
    {
        Popup[] popups =
        [
            TipsPopup,
            SettingsPopup,
            MicInfoPopup,
            SpeakerInfoPopup,
            MicModelInfoPopup,
            SpeakerModelInfoPopup,
            FooterInfoPopup,
            EqPopup,
            MicTestPopup,
        ];
        foreach (var p in popups)
        {
            if (!ReferenceEquals(p, except) && p.IsOpen)
            {
                p.IsOpen = false;
            }
        }
    }

    private void ToggleExclusivePopup(Popup target)
    {
        var openNext = !target.IsOpen;
        CloseAllPopovers(target);
        target.IsOpen = openNext;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_capturingHotkeyId != 0)
        {
            HandleHotkeyCaptureKey(e);
            return;
        }

        if (e.Key == Key.Escape)
        {
            CloseAllPopovers();
        }
    }

    private void BindHotkey_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag || !int.TryParse(tag, out var id))
        {
            return;
        }

        CancelHotkeyCapture();
        _capturingHotkeyId = id;
        _capturingHotkeyBtn = btn;
        btn.Content = "Press keys…";
    }

    private void ClearHotkey_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag && int.TryParse(tag, out var id))
        {
            CancelHotkeyCapture();
            _viewModel.ClearHotkeyBinding(id);
        }
    }

    private void HandleHotkeyCaptureKey(KeyEventArgs e)
    {
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Escape)
        {
            CancelHotkeyCapture();
            return;
        }

        if (key == Key.Back)
        {
            var id = _capturingHotkeyId;
            CancelHotkeyCapture();
            _viewModel.ClearHotkeyBinding(id);
            return;
        }

        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            return;
        }

        uint mods = 0;
        var kb = Keyboard.Modifiers;
        if ((kb & ModifierKeys.Control) != 0) mods |= HotkeyBinding.ModControl;
        if ((kb & ModifierKeys.Alt) != 0) mods |= HotkeyBinding.ModAlt;
        if ((kb & ModifierKeys.Shift) != 0) mods |= HotkeyBinding.ModShift;
        if ((kb & ModifierKeys.Windows) != 0) mods |= HotkeyBinding.ModWin;

        var vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        var slotId = _capturingHotkeyId;
        CancelHotkeyCapture();
        if (vk != 0)
        {
            _viewModel.SetHotkeyBinding(slotId, new HotkeyBinding { Modifiers = mods, VirtualKey = vk });
        }
    }

    private void CancelHotkeyCapture()
    {
        if (_capturingHotkeyId == 0)
        {
            return;
        }

        var id = _capturingHotkeyId;
        var btn = _capturingHotkeyBtn;
        _capturingHotkeyId = 0;
        _capturingHotkeyBtn = null;
        if (btn is not null)
        {
            btn.Content = id switch
            {
                GlobalHotkeyService.HotkeyIdAudioPreset => _viewModel.HotkeyAudioPresetText,
                GlobalHotkeyService.HotkeyIdMicDenoise => _viewModel.HotkeyMicDenoiseText,
                GlobalHotkeyService.HotkeyIdAllBypass => _viewModel.HotkeyAllBypassText,
                GlobalHotkeyService.HotkeyIdPower => _viewModel.HotkeyPowerText,
                _ => "Unbound",
            };
        }
    }

    private void MicHoldRaw_Down(object sender, MouseButtonEventArgs e)
    {
        if (sender is UIElement el && _viewModel.IsActive)
        {
            el.CaptureMouse();
            _viewModel.SetMicHoldRaw(true);
            e.Handled = true;
        }
    }

    private void MicHoldRaw_Up(object sender, MouseButtonEventArgs e)
    {
        if (sender is UIElement el && el.IsMouseCaptured)
        {
            el.ReleaseMouseCapture();
        }

        _viewModel.SetMicHoldRaw(false);
    }

    private void MicHoldRaw_Cancel(object sender, RoutedEventArgs e) =>
        _viewModel.SetMicHoldRaw(false);

    private void SpeakerHoldRaw_Down(object sender, MouseButtonEventArgs e)
    {
        if (sender is UIElement el && _viewModel.IsActive)
        {
            el.CaptureMouse();
            _viewModel.SetSpeakerHoldRaw(true);
            e.Handled = true;
        }
    }

    private void SpeakerHoldRaw_Up(object sender, MouseButtonEventArgs e)
    {
        if (sender is UIElement el && el.IsMouseCaptured)
        {
            el.ReleaseMouseCapture();
        }

        _viewModel.SetSpeakerHoldRaw(false);
    }

    private void SpeakerHoldRaw_Cancel(object sender, RoutedEventArgs e) =>
        _viewModel.SetSpeakerHoldRaw(false);

    private void EqBtn_Click(object sender, RoutedEventArgs e) =>
        ToggleExclusivePopup(EqPopup);

    private void EqPopup_Opened(object? sender, EventArgs e) =>
        UiMotion.AnimatePopoverEnter(EqPopupBody);

    private void EqPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string presetName && Enum.TryParse<EqPreset>(presetName, out var preset))
        {
            _viewModel.ApplyEqPreset(preset);
        }
    }

    private void EqReset_Click(object sender, RoutedEventArgs e) =>
        _viewModel.ResetEq();

    private void TestMicBtn_Click(object sender, RoutedEventArgs e) =>
        ToggleExclusivePopup(MicTestPopup);

    private void MicTestPopup_Opened(object? sender, EventArgs e) =>
        UiMotion.AnimatePopoverEnter(MicTestPopupBody);

    private void MicTestPopup_Closed(object? sender, EventArgs e) =>
        _viewModel.CloseMicTest();

    private async void MicTestRecord_Click(object sender, RoutedEventArgs e) =>
        await _viewModel.ToggleMicTestRecordingAsync();

    private async void MicTestPlay_Click(object sender, RoutedEventArgs e) =>
        await _viewModel.ToggleMicTestPlaybackAsync();

    private void TipsButton_Click(object sender, RoutedEventArgs e) =>
        ToggleExclusivePopup(TipsPopup);

    private void SettingsButton_Click(object sender, RoutedEventArgs e) =>
        ToggleExclusivePopup(SettingsPopup);

    private void MicInfoBtn_Click(object sender, RoutedEventArgs e) =>
        ToggleExclusivePopup(MicInfoPopup);

    private void SpeakerInfoBtn_Click(object sender, RoutedEventArgs e) =>
        ToggleExclusivePopup(SpeakerInfoPopup);

    private void MicModelInfoBtn_Click(object sender, RoutedEventArgs e) =>
        ToggleExclusivePopup(MicModelInfoPopup);

    private void SpeakerModelInfoBtn_Click(object sender, RoutedEventArgs e) =>
        ToggleExclusivePopup(SpeakerModelInfoPopup);

    private void FooterInfoBtn_Click(object sender, RoutedEventArgs e) =>
        ToggleExclusivePopup(FooterInfoPopup);

    private void SettingsButton_HoverChanged(object sender, MouseEventArgs e)
    {
        var angle = (SettingsPopup.IsOpen || SettingsButton.IsMouseOver) ? 45.0 : 0.0;
        UiMotion.AnimateGearAngle(SettingsGearIcon, angle);
    }

    private void TipsPopup_Opened(object? sender, EventArgs e) =>
        UiMotion.AnimatePopoverEnter(TipsPopupBody);

    private void MicInfoPopup_Opened(object? sender, EventArgs e) =>
        UiMotion.AnimatePopoverEnter(MicInfoPopupBody);

    private void SpeakerInfoPopup_Opened(object? sender, EventArgs e) =>
        UiMotion.AnimatePopoverEnter(SpeakerInfoPopupBody);

    private void MicModelInfoPopup_Opened(object? sender, EventArgs e) =>
        UiMotion.AnimatePopoverEnter(MicModelInfoPopupBody);

    private void SpeakerModelInfoPopup_Opened(object? sender, EventArgs e) =>
        UiMotion.AnimatePopoverEnter(SpeakerModelInfoPopupBody);

    private void FooterInfoPopup_Opened(object? sender, EventArgs e) =>
        UiMotion.AnimatePopoverEnter(FooterInfoPopupBody);

    private void SettingsPopup_Opened(object? sender, EventArgs e)
    {
        UiMotion.AnimateGearAngle(SettingsGearIcon, 45.0);
        UiMotion.AnimatePopoverEnter(SettingsPopupBody);
    }

    private void SettingsPopup_Closed(object? sender, EventArgs e)
    {
        CancelHotkeyCapture();
        UiMotion.AnimateGearAngle(SettingsGearIcon, SettingsButton.IsMouseOver ? 45.0 : 0.0);
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void MaxRestore_Click(object sender, RoutedEventArgs e)
    {
        if (_isMiniMode)
        {
            return;
        }

        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void CloseToTray_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.SetMicHoldRaw(false);
        _viewModel.SetSpeakerHoldRaw(false);
        Close();
    }

    private void MiniToggle_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();

        if (!_isMiniMode)
        {
            _savedWindowState = WindowState;
            if (WindowState == WindowState.Maximized)
            {
                WindowState = WindowState.Normal;
            }

            _savedLeft = Left;
            _savedTop = Top;
            _savedWidth = Width;
            _savedHeight = Height;
            _savedMinWidth = MinWidth;
            _savedMinHeight = MinHeight;

            _isMiniMode = true;
            FullDeckRoot.Visibility = Visibility.Collapsed;
            MiniBarRoot.Visibility = Visibility.Visible;
            ResizeMode = ResizeMode.NoResize;
            Topmost = true;
            MinWidth = 396;
            MinHeight = 56;
            Width = 396;
            Height = 56;
        }
        else
        {
            _isMiniMode = false;
            Topmost = false;
            ResizeMode = ResizeMode.CanResize;
            MiniBarRoot.Visibility = Visibility.Collapsed;
            FullDeckRoot.Visibility = Visibility.Visible;
            MinWidth = _savedMinWidth;
            MinHeight = _savedMinHeight;
            Width = _savedWidth;
            Height = _savedHeight;
            Left = _savedLeft;
            Top = _savedTop;
            WindowState = _savedWindowState;
            SyncPresetPill(animate: false);
            SyncAudioPresetPill(animate: false);
            SyncTierPill(animate: false);
            SyncInboundTierPill(animate: false);
        }

        SyncAmbientGlow();
    }

    private void MiniBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isMiniMode && e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }
}
