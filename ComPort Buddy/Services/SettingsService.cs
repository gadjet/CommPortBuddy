using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace ComPortBuddy.Services;

public sealed class AppSettings
{
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double WindowWidth { get; set; } = 350;
    public double WindowOpacity { get; set; } = 0.94;
    public bool AlwaysOnTop { get; set; } = false;
    public bool LockPosition { get; set; } = false;
    public bool ShowToastNotifications { get; set; } = true;
    public bool ShowSystemAndBluetooth { get; set; } = false;
    public bool CheckBusyStatus { get; set; } = true;
    public Dictionary<string, string> Nicknames { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> BaudRates { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public static class SettingsService
{
    private const string StartupRunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupValueName = "ComPortBuddy";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public static string SettingsDirectory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ComPortBuddy");

    public static string SettingsFilePath { get; } =
        Path.Combine(SettingsDirectory, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                var json = File.ReadAllText(SettingsFilePath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded is not null)
                {
                    loaded.Nicknames ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    loaded.BaudRates ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    loaded.WindowOpacity = Math.Clamp(loaded.WindowOpacity, 0.45, 1.0);
                    loaded.WindowWidth = Math.Clamp(loaded.WindowWidth, 290, 560);
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall back to defaults if corrupted
        }

        return new AppSettings();
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(SettingsDirectory);
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(SettingsFilePath, json);
        }
        catch
        {
            // Ignore transient IO failures
        }
    }

    public static bool IsStartWithWindowsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupRunKey, writable: false);
            var val = key?.GetValue(StartupValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public static void SetStartWithWindows(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupRunKey, writable: true);
            if (key is null) return;

            if (enabled)
            {
                var exePath = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    key.SetValue(StartupValueName, $"\"{exePath}\"");
                }
            }
            else
            {
                key.DeleteValue(StartupValueName, throwOnMissingValue: false);
            }
        }
        catch
        {
            // Ignore registry permission issues
        }
    }
}
