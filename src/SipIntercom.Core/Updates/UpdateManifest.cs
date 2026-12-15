using System.Text.Json;

namespace SipIntercom.Core.Updates;

/// <summary>
/// Content of <c>version.json</c> at the update source, written by the release workflow:
/// <code>{ "Version": "1.2.0", "File": "SipIntercom.exe", "Sha256": "…" }</code>
/// </summary>
public sealed class UpdateManifest
{
    public string Version { get; set; } = "";

    /// <summary>File name (relative to <c>version.json</c>) or absolute http(s) URL of the new exe.</summary>
    public string File { get; set; } = "SipIntercom.exe";

    /// <summary>SHA-256 of the exe as hex string; the download is rejected if it does not match.</summary>
    public string Sha256 { get; set; } = "";

    public AppVersion ParsedVersion => AppVersion.Parse(Version);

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
        return manifest;
    }
}

public sealed class UpdateException : Exception
{
    public UpdateException(string message) : base(message) { }
    public UpdateException(string message, Exception inner) : base(message, inner) { }
}
