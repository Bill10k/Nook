using System.IO;
using System.Security;
using Microsoft.Win32;

namespace LiveShelf;

/// <summary>What Windows will do at the next sign-in. <c>OtherPath</c> is set when it starts a different copy.</summary>
internal readonly record struct StartupState(bool Enabled, string? OtherPath);

/// <summary>
/// "Start with Windows". The current user's Run key is the only record of it, so Settings cannot
/// disagree with Windows. Nothing here needs administrator rights.
/// </summary>
internal sealed class StartupRegistration(
    string? exePath,
    string runKey = @"Software\Microsoft\Windows\CurrentVersion\Run",
    string approvedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run")
{
    // packaging/Nook.iss removes this value on uninstall.
    internal const string ValueName = "Nook";

    internal StartupState Read()
    {
        try
        {
            using var run = Registry.CurrentUser.OpenSubKey(runKey);
            if (run?.GetValue(ValueName) is not string command)
            {
                return default;
            }

            // A moved or deleted copy will not start, and Task Manager can switch an entry off.
            var path = command.StartsWith('"') ? command.Split('"')[1] : command;
            if (!File.Exists(path) || IsDisabledInWindows())
            {
                return default;
            }

            return new StartupState(true, string.Equals(path, exePath, StringComparison.OrdinalIgnoreCase) ? null : path);
        }
        catch (Exception ex) when (IsRegistryFailure(ex))
        {
            return default;
        }
    }

    /// <summary>Returns null on success, otherwise why nothing changed.</summary>
    internal string? Set(bool enabled)
    {
        if (enabled && UnsuitablePathReason() is { } reason)
        {
            return reason;
        }

        try
        {
            if (enabled)
            {
                using var run = Registry.CurrentUser.CreateSubKey(runKey);
                run.SetValue(ValueName, $"\"{exePath}\"");
            }
            else
            {
                DeleteOwnValue(runKey);
            }

            // Drops a "disabled" mark left by Task Manager, so the new choice takes effect.
            DeleteOwnValue(approvedKey);
        }
        catch (Exception ex) when (IsRegistryFailure(ex))
        {
            return $"Windows would not let Nook change the startup setting. {ex.Message}";
        }

        return Read().Enabled == enabled ? null : "Windows did not keep the change.";
    }

    private string? UnsuitablePathReason()
    {
        if (exePath is null || !string.Equals(Path.GetFileName(exePath), "Nook.exe", StringComparison.OrdinalIgnoreCase))
        {
            return "Start Nook from Nook.exe to use this setting.";
        }

        if (exePath.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase))
        {
            return "Nook is running from a temporary folder (for example straight out of a zip). Move it to a permanent folder first.";
        }

        if (exePath.StartsWith(@"\\", StringComparison.Ordinal) ||
            new DriveInfo(Path.GetPathRoot(exePath)!).DriveType is DriveType.Network or DriveType.Removable)
        {
            return "Nook is running from a network or removable drive, which may be missing at sign-in.";
        }

        return null;
    }

    private bool IsDisabledInWindows()
    {
        using var approved = Registry.CurrentUser.OpenSubKey(approvedKey);
        return approved?.GetValue(ValueName) is byte[] { Length: > 0 } state && (state[0] & 1) == 1;
    }

    private static void DeleteOwnValue(string keyPath)
    {
        using var key = Registry.CurrentUser.OpenSubKey(keyPath, writable: true);
        key?.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    private static bool IsRegistryFailure(Exception ex) =>
        ex is UnauthorizedAccessException or SecurityException or IOException;
}
