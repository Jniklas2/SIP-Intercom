using System.Text.Json;

namespace SipIntercom.Core.Updates;

/// <summary>
/// Content of <c>version.json</c> at the update source, written by the release workflow:
/// <code>{ "Version": "1.2.0", "File": "SipIntercom.exe", "Sha256": "…", "AndroidFile": "SipIntercom.apk", "AndroidSha256": "…" }</code>
/// The Android fields are optional (only if the release has an APK); older Windows versions ignore them.
/// </summary>
public sealed class UpdateManifest
{
    public string Version { get; set; } = "";

    /// <summary>File name (relative to <c>version.json</c>) or absolute http(s) URL of the new exe.</summary>
    public string File { get; set; } = "SipIntercom.exe";

    /// <summary>SHA-256 of the exe as hex string; the download is rejected if it does not match.</summary>
    public string Sha256 { get; set; } = "";

    /// <summary>File name or URL of the Android APK, if the release has one.</summary>
    public string? AndroidFile { get; set; }

    /// <summary>SHA-256 of the APK as hex string.</summary>
    public string? AndroidSha256 { get; set; }

    public AppVersion ParsedVersion => AppVersion.Parse(Version);

    public bool HasAndroid => !string.IsNullOrWhiteSpace(AndroidFile) && !string.IsNullOrEmpty(AndroidSha256);

    /// <summary>The same release with the APK as <see cref="File"/>, so that the download works as for the exe.</summary>
    public UpdateManifest ForAndroid()
    {
        if (!HasAndroid) throw new UpdateException("version.json enthält keine Android-App (AndroidFile, AndroidSha256).");
        return new UpdateManifest { Version = Version, File = AndroidFile!, Sha256 = AndroidSha256! };
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static UpdateManifest Parse(string json)
    {
        UpdateManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<UpdateManifest>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new UpdateException($"version.json ist kein gültiges JSON: {ex.Message}", ex);
        }

        if (manifest == null) throw new UpdateException("version.json ist leer.");
        if (!AppVersion.TryParse(manifest.Version, out _)) throw new UpdateException($"version.json: ungültige Version '{manifest.Version}'.");
        if (string.IsNullOrWhiteSpace(manifest.File)) throw new UpdateException("version.json: File fehlt.");
        manifest.Sha256 = manifest.Sha256?.Trim().ToLowerInvariant() ?? "";
        if (manifest.Sha256.Length != 64 || !manifest.Sha256.All(Uri.IsHexDigit))
        {
            throw new UpdateException("version.json: Sha256 fehlt oder ist ungültig.");
        }
        if (!string.IsNullOrWhiteSpace(manifest.AndroidFile))
        {
            manifest.AndroidSha256 = manifest.AndroidSha256?.Trim().ToLowerInvariant() ?? "";
            if (manifest.AndroidSha256.Length != 64 || !manifest.AndroidSha256.All(Uri.IsHexDigit))
            {
                throw new UpdateException("version.json: AndroidSha256 fehlt oder ist ungültig.");
            }
        }
        return manifest;
    }
}

public sealed class UpdateException : Exception
{
    public UpdateException(string message) : base(message) { }
    public UpdateException(string message, Exception inner) : base(message, inner) { }
}
