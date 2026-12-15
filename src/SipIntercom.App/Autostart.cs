using Microsoft.Win32;

namespace SipIntercom.App;

/// <summary>
/// Start with Windows via the per-user Run key (HKCU\Software\Microsoft\Windows\CurrentVersion\Run).
/// Not part of appsettings.json, because it belongs to the exe on this PC.
/// </summary>
public static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "SipIntercom";

    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) is string;
    }

    /// <summary>True if the start with Windows runs <paramref name="exe"/>.</summary>
    public static bool PointsTo(string? exe)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        if (key?.GetValue(ValueName) is not string command || string.IsNullOrEmpty(exe)) return false;
        var trimmed = command.TrimStart();
        var registered = trimmed.StartsWith('"') ? trimmed[1..].Split('"')[0] : trimmed.Split(' ')[0];
        return string.Equals(registered, exe, StringComparison.OrdinalIgnoreCase);
    }

    /// <param name="configArgument">Configuration path passed on the command line, or null for the default.</param>
    public static void Set(bool enabled, string? configArgument)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (!enabled)
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
            return;
        }

        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Programmpfad unbekannt.");
        var command = $"\"{exe}\"";
        if (!string.IsNullOrEmpty(configArgument))
        {
            command += $" \"{configArgument}\"";
        }
        key.SetValue(ValueName, command);
    }

}
