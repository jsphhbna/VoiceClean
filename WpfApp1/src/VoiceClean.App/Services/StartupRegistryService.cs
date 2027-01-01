using Microsoft.Win32;

namespace VoiceClean.App.Services;

/// <summary>
/// Manages optional Start-with-Windows registration under HKCU\...\Run (no admin required).
/// Quotes the executable path and appends --minimized safely.
/// </summary>
public static class StartupRegistryService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ValueName = "VoiceClean";

    public static string BuildStartupCommand(string executablePath)
    {
        var trimmed = executablePath.Trim().Trim('"');
        return $"\"{trimmed}\" --minimized";
    }

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(ValueName) is string value && !string.IsNullOrWhiteSpace(value);
        }
        catch
        {
            return false;
        }
    }

    public static void SetEnabled(bool enabled)
    {
        var exePath = Environment.ProcessPath;
        if (enabled && string.IsNullOrWhiteSpace(exePath))
        {
            throw new InvalidOperationException("Could not determine VoiceClean executable path.");
        }

        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
            ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);

        if (enabled)
        {
            key.SetValue(ValueName, BuildStartupCommand(exePath!), RegistryValueKind.String);
        }
        else
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }
}
