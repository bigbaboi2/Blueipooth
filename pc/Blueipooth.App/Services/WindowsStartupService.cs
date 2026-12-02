using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace Blueipooth.App.Services;

/// <summary>
/// Manages Windows startup registration under HKCU\Software\Microsoft\Windows\CurrentVersion\Run.
/// </summary>
public static class WindowsStartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppValueName = "Blueipooth";

    public static bool IsEnabled()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(AppValueName) is string value && !string.IsNullOrWhiteSpace(value);
        }
        catch
        {
            return false;
        }
    }

    public static bool SetEnabled(bool enabled, bool startMinimized)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key is null) return false;

            if (!enabled)
            {
                key.DeleteValue(AppValueName, throwOnMissingValue: false);
                return true;
            }

            string? exePath = ResolveExecutablePath();
            if (string.IsNullOrWhiteSpace(exePath)) return false;

            string command = startMinimized
                ? $"\"{exePath}\" --minimized"
                : $"\"{exePath}\"";

            key.SetValue(AppValueName, command, RegistryValueKind.String);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? ResolveExecutablePath()
    {
        string? processPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(processPath))
            processPath = Process.GetCurrentProcess().MainModule?.FileName;

        if (!string.IsNullOrWhiteSpace(processPath) &&
            !Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return processPath;
        }

        string appHostCandidate = Path.Combine(AppContext.BaseDirectory, "Blueipooth.App.exe");
        return File.Exists(appHostCandidate) ? appHostCandidate : processPath;
    }
}
