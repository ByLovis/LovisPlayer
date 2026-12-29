using System.Diagnostics;
using Microsoft.Win32;

namespace LovisPlayer.Desktop.Services;

internal static class UpdateInstaller
{
    internal static bool Installed
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ByLovis.LovisPlayer_is1");
                return key?.GetValue("InstallLocation") is string dir && Path.IsPathFullyQualified(dir) &&
                    string.Equals(Path.GetFullPath(Path.Combine(dir, "LovisPlayer.exe")), Environment.ProcessPath,
                        StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException
                or System.Security.SecurityException) { return false; }
        }
    }

    internal static void Launch(string path, Version expected, bool installed)
    {
        var info = FileVersionInfo.GetVersionInfo(path);
        if (info.ProductName?.Trim() != "LovisPlayer" || info.CompanyName?.Trim() != "ByLovis" ||
            info.FileVersion?.Trim() != $"{expected}.0")
            throw new InvalidDataException();

        var start = new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(path)! };
        // A portable copy must never silently overwrite another installation.
        if (installed)
        {
            if (!Installed) throw new InvalidOperationException();
            start.ArgumentList.Add("/SILENT");
            start.ArgumentList.Add("/SP-");
            start.ArgumentList.Add("/NORESTART");
            start.ArgumentList.Add("/NOCLOSEAPPLICATIONS");
            start.ArgumentList.Add($"/DIR={Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)}");
            start.ArgumentList.Add($"/LOVISUPDATEPID={Environment.ProcessId}");
        }
        using var process = Process.Start(start) ?? throw new InvalidOperationException();
    }

    internal static string Folder(PlayerServices app) => Path.Combine(app.Store.DirectoryPath, "updates");

    internal static void Delete(string file)
    {
        try { File.Delete(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // Called only after obtaining the single-instance lease. A setup executable
    // may still be locked when it restarts the app, so retry on the next launch.
    internal static void CleanPrevious(PlayerServices app)
    {
        string directory = Folder(app);
        if (!Directory.Exists(directory)) return;
        try
        {
            if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)) return;
            foreach (string path in Directory.EnumerateFiles(directory, "*-LovisPlayer-*-Setup-x64.exe*"))
            {
                var name = Path.GetFileName(path);
                if (name.Length > 32 && name[32] == '-' && Guid.TryParseExact(name[..32], "N", out _) &&
                    (name.EndsWith(".exe", StringComparison.Ordinal) || name.EndsWith(".exe.part", StringComparison.Ordinal)))
                    Delete(path);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
