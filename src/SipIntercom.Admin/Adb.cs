using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using SipIntercom.Core.Provisioning;

namespace SipIntercom.Admin;

/// <summary>Finds adb.exe (or downloads Google's platform tools) and runs it.</summary>
public sealed class Adb
{
    public const string DownloadUrl = "https://dl.google.com/android/repository/platform-tools-latest-windows.zip";
    public const string LicenseUrl = "https://developer.android.com/studio/releases/platform-tools";

    private static readonly string LocalDirectory = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SipIntercom");

    public string Path { get; }

    private Adb(string path) => Path = path;

    /// <summary>adb.exe next to this program, in PATH or downloaded earlier; null if none.</summary>
    public static Adb? Find()
    {
        var candidates = new List<string>
        {
            System.IO.Path.Combine(AppContext.BaseDirectory, "adb.exe"),
            System.IO.Path.Combine(AppContext.BaseDirectory, "platform-tools", "adb.exe"),
        };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            candidates.Add(System.IO.Path.Combine(dir.Trim('"'), "adb.exe"));
        }
        candidates.Add(System.IO.Path.Combine(LocalDirectory, "platform-tools", "adb.exe"));
        return candidates.Where(File.Exists).Select(p => new Adb(p)).FirstOrDefault();
    }

    /// <summary>Downloads the Android platform tools to %LOCALAPPDATA%\SipIntercom\platform-tools.</summary>
    public static async Task<Adb> DownloadAsync(Action<string> log, CancellationToken ct)
    {
        log("Lade adb (Android Platform-Tools) von Google …");
        Directory.CreateDirectory(LocalDirectory);
        var zip = System.IO.Path.Combine(LocalDirectory, "platform-tools.zip");
        using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) })
        using (var response = await http.GetAsync(DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            response.EnsureSuccessStatusCode();
            await using var file = File.Create(zip);
            await response.Content.CopyToAsync(file, ct);
        }

        var target = System.IO.Path.Combine(LocalDirectory, "platform-tools");
        if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
        ZipFile.ExtractToDirectory(zip, LocalDirectory); // the zip contains the folder platform-tools
        File.Delete(zip);

        var adb = System.IO.Path.Combine(target, "adb.exe");
        if (!File.Exists(adb)) throw new FileNotFoundException("adb.exe fehlt im heruntergeladenen Paket.", adb);
        log("adb gespeichert in " + target);
        return new Adb(adb);
    }

    /// <summary>
    /// Starts the adb server once without redirected output: the server inherits the handles otherwise and
    /// keeps them open, so reading the output of the first command would never end.
    /// </summary>
    public async Task StartServerAsync(CancellationToken ct)
    {
        using var process = Process.Start(new ProcessStartInfo(Path, "start-server")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        await process.WaitForExitAsync(ct);
    }

    /// <summary>Runs adb; install may take minutes, everything else is stopped after one minute.</summary>
    public async Task<AdbResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken ct)
    {
        var info = new ProcessStartInfo(Path)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);

        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var error = process.StandardError.ReadToEndAsync(ct);

        var timeout = arguments.Contains("install") ? TimeSpan.FromMinutes(10) : TimeSpan.FromMinutes(1);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            ct.ThrowIfCancellationRequested();
            return new AdbResult(-1, $"Zeitüberschreitung nach {timeout.TotalMinutes:0} min");
        }

        var text = (await output + Environment.NewLine + await error).Trim();
        return new AdbResult(process.ExitCode, text);
    }
}
