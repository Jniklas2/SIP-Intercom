using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;
using SipIntercom.Core.Updates;

namespace SipIntercom.App;

/// <summary>
/// The program runs from a fixed per-user folder, <c>%LOCALAPPDATA%\Programs\SipIntercom</c>, so that it can replace
/// itself on updates. Started from anywhere else (e.g. the Downloads folder), the release exe copies itself there and
/// starts that copy instead. Local builds (not single-file) and <c>--portable</c> run where they are.
/// </summary>
public static class Installation
{
    public const string ExeName = "SipIntercom.exe";

    public static string InstallDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "SipIntercom");

    public static string InstalledExe { get; } = Path.Combine(InstallDirectory, ExeName);

    /// <summary>The new version, downloaded and verified, waiting to be swapped in.</summary>
    public static string PendingExe => InstalledExe + ".new";

    /// <summary>The previous version after a swap; deleted on the next start.</summary>
    public static string PreviousExe => InstalledExe + ".old";

    public static AppVersion CurrentVersion { get; } = ReadVersion(
        typeof(Installation).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    /// <summary>SHA-256 of the running exe, computed once in the background.</summary>
    public static Task<string> CurrentSha256 => _currentSha256.Value;

    private static readonly Lazy<Task<string>> _currentSha256 = new(() =>
        Task.Run(() => UpdateSource.HashFileAsync(Environment.ProcessPath ?? throw new IOException("Programmpfad unbekannt."))));

    /// <summary>
    /// True for the published single exe, false for a local build (dotnet build / run), which has its
    /// SipIntercom.dll next to the exe. (Assembly.Location would work too, but triggers the single-file warning IL3000.)
    /// </summary>
    public static bool IsSingleFile { get; } =
        !File.Exists(Path.Combine(AppContext.BaseDirectory, typeof(Installation).Assembly.GetName().Name + ".dll"));

    public static bool IsRunningInstalled =>
        string.Equals(Path.GetFullPath(Environment.ProcessPath ?? ""), InstalledExe, StringComparison.OrdinalIgnoreCase);

    /// <summary>Only the installed release exe updates itself.</summary>
    public static bool CanSelfUpdate => IsSingleFile && IsRunningInstalled;

    private static AppVersion ReadVersion(string? text) =>
        AppVersion.TryParse(text, out var version) ? version : AppVersion.Parse("0.0.0");

    /// <summary>
    /// If this exe is not the installed one, installs it (unless the installed one is the same or newer) and
    /// starts the installed exe with the same arguments. Returns true if this process should exit.
    /// </summary>
    public static bool TryHandOff(IReadOnlyList<string> arguments, ILogger logger)
    {
        if (!IsSingleFile || IsRunningInstalled)
        {
            return false;
        }

        var self = Environment.ProcessPath;
        if (string.IsNullOrEmpty(self))
        {
            return false;
        }

        var forward = arguments.ToList();
        var updateFolder = FindUpdateFolder(Path.GetDirectoryName(self)!, logger);
        if (updateFolder != null)
        {
            forward.Add(StartupOptions.SourcePrefix + updateFolder);
        }
        try
        {
            var installed = File.Exists(InstalledExe) ? ReadVersion(FileVersionInfo.GetVersionInfo(InstalledExe).ProductVersion) : null;
            // Replace the installed exe if it is a different file and this one is not older; from the update
            // folder always, because what lies there is authoritative (also a rebuild or a version put back).
            bool install = installed == null ||
                           ((updateFolder != null || !(installed > CurrentVersion)) && !SameFile(self, InstalledExe));
            if (install)
            {
                logger.LogInformation("Installing version {Version} to {Path} (installed: {Installed}).",
                    CurrentVersion, InstalledExe, installed?.ToString() ?? "none");
                Directory.CreateDirectory(InstallDirectory);
                var part = InstalledExe + ".part";
                File.Copy(self, part, overwrite: true);
                RemoveDownloadMark(part);
                Swap(part);
                forward.Add(StartupOptions.Replace); // an older installed version may still be running
            }
            else
            {
                logger.LogInformation("Version {Installed} is already installed in {Path}, starting it.", installed, InstallDirectory);
            }

            EnsureShortcuts(arguments, logger);
            Start(InstalledExe, forward);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Installing to {Path} failed, running from {Self}.", InstallDirectory, self);
            return false;
        }
    }

    private static bool SameFile(string a, string b) =>
        new FileInfo(a).Length == new FileInfo(b).Length &&
        UpdateSource.HashFileAsync(a).GetAwaiter().GetResult() == UpdateSource.HashFileAsync(b).GetAwaiter().GetResult();

    /// <summary>
    /// Shortcuts to the installed exe on the desktop and in the start menu, created when the program is started
    /// from somewhere else (first installation or a manual update). Automatic updates do not recreate one the
    /// user deleted.
    /// </summary>
    private static void EnsureShortcuts(IReadOnlyList<string> arguments, ILogger logger)
    {
        var config = arguments.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));
        foreach (var lnk in new[] { Shortcut.DesktopPath, Shortcut.StartMenuPath })
        {
            try
            {
                if (Shortcut.PointsTo(lnk, InstalledExe)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(lnk)!);
                Shortcut.Create(lnk, InstalledExe, config == null ? null : $"\"{config}\"", "SIP-Intercom");
                logger.LogInformation("Shortcut created: {Path}.", lnk);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Creating the shortcut {Path} failed.", lnk);
            }
        }
    }

    /// <summary>
    /// The folder the exe was started from counts as update folder if it holds a <c>version.json</c> (a share
    /// prepared by the administrator); Downloads, Desktop and the like do not. A mapped network drive is turned
    /// into its UNC path, so that it still works when the drive is not connected.
    /// </summary>
    private static string? FindUpdateFolder(string directory, ILogger logger)
    {
        try
        {
            if (!File.Exists(Path.Combine(directory, UpdateSource.ManifestName)))
            {
                return null;
            }
            var folder = ToUncPath(directory);
            logger.LogInformation("Started from update folder {Folder}.", folder);
            return folder;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string ToUncPath(string path)
    {
        if (path.Length < 2 || path[1] != ':' || !char.IsAsciiLetter(path[0]))
        {
            return path;
        }

        var drive = path[..2];
        int length = 512;
        var remote = new StringBuilder(length);
        if (WNetGetConnection(drive, remote, ref length) != 0 || remote.Length == 0)
        {
            return path; // a local drive
        }
        return remote.ToString().TrimEnd('\\') + path[2..];
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetGetConnection(string localName, StringBuilder remoteName, ref int length);

    /// <summary>
    /// Puts <paramref name="newExe"/> in place of the installed exe. A running exe cannot be overwritten on Windows,
    /// but it can be renamed, so the current one becomes <c>.old</c> first.
    /// </summary>
    public static void Swap(string newExe)
    {
        bool movedOld = false;
        if (File.Exists(InstalledExe))
        {
            TryDelete(PreviousExe);
            File.Move(InstalledExe, PreviousExe, overwrite: true);
            movedOld = true;
        }

        try
        {
            File.Move(newExe, InstalledExe);
        }
        catch when (movedOld)
        {
            File.Move(PreviousExe, InstalledExe); // put the old version back
            throw;
        }
    }

    /// <summary>Removes what an earlier swap or download left behind. Best effort.</summary>
    public static void CleanUp()
    {
        if (!IsRunningInstalled) return;
        TryDelete(PreviousExe);
        TryDelete(InstalledExe + ".part");
        TryDelete(PendingExe + ".part");
    }

    public static void Start(string exe, IEnumerable<string> arguments)
    {
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }
        Process.Start(info)?.Dispose();
    }

    /// <summary>
    /// The copy would keep the "downloaded from the internet" mark of the original and Windows would ask again on every
    /// start; the user already started this exe, so remove it.
    /// </summary>
    private static void RemoveDownloadMark(string path) => TryDelete(path + ":Zone.Identifier");

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            // Still in use or not allowed; try again next time.
        }
    }
}
