using System.IO;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace SipIntercom.App;

/// <summary>
/// Finds the FFmpeg DLLs. Order: a folder <c>ffmpeg</c> next to the exe (lets you swap in your own
/// FFmpeg build), then the DLLs embedded in the exe, unpacked once to
/// <c>%LOCALAPPDATA%\SipIntercom\ffmpeg\&lt;hash&gt;</c>. Returns null if neither exists, then
/// SIPSorcery searches the PATH.
/// </summary>
public static class FFmpegLocator
{
    private const string ResourcePrefix = "ffmpeg/";

    public static string? Prepare(ILogger logger)
    {
        var besideExe = Path.Combine(AppContext.BaseDirectory, "ffmpeg");
        if (Directory.Exists(besideExe))
        {
            logger.LogInformation("Using FFmpeg from {Path}.", besideExe);
            return besideExe;
        }

        var assembly = typeof(FFmpegLocator).Assembly;
        var resources = assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (resources.Length == 0)
        {
            return null;
        }

        var contents = resources.ToDictionary(n => n, n =>
        {
            using var stream = assembly.GetManifestResourceStream(n)!;
            var buffer = new byte[stream.Length];
            stream.ReadExactly(buffer);
            return buffer;
        });

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (name, data) in contents)
        {
            hash.AppendData(System.Text.Encoding.UTF8.GetBytes(name));
            hash.AppendData(data);
        }
        var id = Convert.ToHexString(hash.GetHashAndReset())[..16].ToLowerInvariant();

        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SipIntercom", "ffmpeg");
        var dir = Path.Combine(root, id);
        var marker = Path.Combine(dir, ".complete");

        if (!File.Exists(marker))
        {
            Directory.CreateDirectory(dir);
            foreach (var (name, data) in contents)
            {
                var target = Path.Combine(dir, name[ResourcePrefix.Length..]);
                if (File.Exists(target) && new FileInfo(target).Length == data.Length)
                {
                    continue; // Left from an interrupted run or unpacked by a second instance.
                }
                var temp = target + "." + Environment.ProcessId + ".tmp";
                File.WriteAllBytes(temp, data);
                File.Move(temp, target, overwrite: true);
            }
            File.WriteAllText(marker, "");
            logger.LogInformation("Unpacked FFmpeg to {Path}.", dir);
        }

        // Remove folders of older versions; a folder still in use by another process stays until next time.
        foreach (var old in Directory.EnumerateDirectories(root).Where(d => !string.Equals(d, dir, StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                Directory.Delete(old, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug("Old FFmpeg folder {Path} is still in use.", old);
            }
        }

        return dir;
    }
}
