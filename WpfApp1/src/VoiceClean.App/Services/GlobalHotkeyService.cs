using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;
using VoiceClean.Core.State;

namespace VoiceClean.App.Services;

/// <summary>
/// Leak-free Win32 RegisterHotKey / UnregisterHotKey service attached via HwndSource.AddHook.
/// Uses NO low-level keyboard hook (WH_KEYBOARD_LL) and never steals window focus.
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    public const int HotkeyIdAudioPreset = 1;
    public const int HotkeyIdMicDenoise = 2;
    public const int HotkeyIdAllBypass = 3;
    public const int HotkeyIdPower = 4;

    private const int WmHotkey = 0x0312;
    private const uint ModNoRepeat = 0x4000;
    private const int ErrorHotkeyAlreadyRegistered = 1409;

    private readonly nint _hwnd;
    private readonly HwndSource? _source;
    private readonly HashSet<int> _registeredIds = [];
    private bool _disposed;

    public GlobalHotkeyService(nint hwnd)
    {
        _hwnd = hwnd;
        _source = HwndSource.FromHwnd(hwnd);
        _source?.AddHook(WndProc);
    }

    public event Action<int>? HotkeyPressed;

    /// <summary>
    /// Unregisters all existing hotkeys and registers the supplied bindings.
    /// Returns a map of hotkey ID -> user-friendly error text for any slot that failed.
    /// </summary>
    public Dictionary<int, string> ApplyBindings(
        HotkeyBinding audioPreset,
        HotkeyBinding micDenoise,
        HotkeyBinding allBypass,
        HotkeyBinding power)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        UnregisterAll();

        var errors = new Dictionary<int, string>();
        if (_hwnd == 0)
        {
            return errors;
        }

        TryRegister(HotkeyIdAudioPreset, audioPreset, errors);
        TryRegister(HotkeyIdMicDenoise, micDenoise, errors);
        TryRegister(HotkeyIdAllBypass, allBypass, errors);
        TryRegister(HotkeyIdPower, power, errors);
        return errors;
    }

    public void UnregisterAll()
    {
        foreach (var id in _registeredIds)
        {
            try
            {
                _ = UnregisterHotKey(_hwnd, id);
            }
            catch
            {
                // Window handle may already be torn down
            }
        }

        _registeredIds.Clear();
    }

    public static string FormatKeyName(uint virtualKey)
    {
        if (virtualKey == 0)
        {
            return string.Empty;
        }

        try
        {
            var key = KeyInterop.KeyFromVirtualKey((int)virtualKey);
            return key switch
            {
                Key.OemTilde => "`",
                Key.OemMinus => "-",
                Key.OemPlus => "=",
                Key.OemOpenBrackets => "[",
                Key.OemCloseBrackets => "]",
                Key.OemPipe => "\\",
                Key.OemSemicolon => ";",
                Key.OemQuotes => "'",
                Key.OemComma => ",",
                Key.OemPeriod => ".",
                Key.OemQuestion => "/",
                _ when key >= Key.D0 && key <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
                _ => key.ToString(),
            };
        }
        catch
        {
            return $"VK_{virtualKey:X2}";
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        UnregisterAll();
        _source?.RemoveHook(WndProc);
    }

    private void TryRegister(int id, HotkeyBinding binding, Dictionary<int, string> errors)
    {
        if (!binding.IsBound)
        {
            return;
        }

        var ok = RegisterHotKey(_hwnd, id, binding.Modifiers | ModNoRepeat, binding.VirtualKey);
        if (ok)
        {
            _registeredIds.Add(id);
        }
        else
        {
            var err = Marshal.GetLastWin32Error();
            var label = HotkeyBinding.Format(binding, FormatKeyName);
            errors[id] = err == ErrorHotkeyAlreadyRegistered
                ? $"{label} is already in use by another app."
                : $"Could not register {label} (Win32 {err}).";
        }
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WmHotkey)
        {
            var id = wParam.ToInt32();
            if (_registeredIds.Contains(id))
            {
                HotkeyPressed?.Invoke(id);
                handled = true;
            }
        }

        return 0;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(nint hWnd, int id);
}
