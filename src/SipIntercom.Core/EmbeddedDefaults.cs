using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace SipIntercom.Core;

/// <summary>
/// Administrator settings appended to the end of SipIntercom.exe (by the admin tool), so that a copied exe already
/// knows the PBX and the update source. Layout at the end of the file: JSON (UTF-8), its length (4 bytes, little
/// endian), <see cref="Marker"/>. Windows and the .NET single-file host ignore data after the bundle.
/// </summary>
public static class EmbeddedDefaults
{
    private static readonly byte[] Marker = "SIPINTERCOM-POLICY-1"u8.ToArray();
    private const int MaxLength = 1024 * 1024;

    /// <summary>The settings appended to <paramref name="path"/>, or null.</summary>
    public static string? Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Read(stream);
    }

    public static string? Read(Stream stream)
    {
        var (start, length) = Locate(stream);
        if (length < 0) return null;
        var json = new byte[length];
        stream.Position = start;
        stream.ReadExactly(json);
        return Encoding.UTF8.GetString(json);
    }

    /// <summary>Loads them as policy (lowest priority source); empty if there are none.</summary>
    public static ConfigPolicy Load(string? exePath)
    {
        if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath)) return ConfigPolicy.Empty;
        var json = Read(exePath);
        return json == null ? ConfigPolicy.Empty : ConfigPolicy.Parse(json, "Vorgaben in " + Path.GetFileName(exePath));
    }

    /// <summary>
    /// Writes <paramref name="policyJson"/> to the end of the exe, replacing settings appended before. Null removes
    /// them. Returns the new SHA-256 (hex) for version.json.
    /// </summary>
    public static string Write(string path, string? policyJson)
    {
        if (policyJson != null)
        {
            ConfigPolicy.Parse(policyJson); // only valid settings
        }
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var (start, length) = Locate(stream);
            stream.SetLength(length < 0 ? stream.Length : start);
            if (policyJson != null)
            {
                var json = Encoding.UTF8.GetBytes(policyJson);
                if (json.Length > MaxLength) throw new ConfigException("Die Vorgaben sind zu groß.");
                stream.Position = stream.Length;
                stream.Write(json);
                Span<byte> size = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(size, json.Length);
                stream.Write(size);
                stream.Write(Marker);
            }
        }
        using var read = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(read));
    }

    /// <summary>
    /// Stamps SipIntercom.exe in an update folder and puts its new SHA-256 into the folder's version.json (the other
    /// entries, e.g. the APK, stay). Returns the version from version.json.
    /// </summary>
    public static string StampUpdateFolder(string folder, string? policyJson)
    {
        var manifestPath = Path.Combine(folder, "version.json");
        if (!File.Exists(manifestPath)) throw new ConfigException($"In {folder} liegt keine version.json (aus dem Release).");
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath)) as JsonObject
            ?? throw new ConfigException("version.json ist kein JSON-Objekt.");
        var file = manifest["File"]?.GetValue<string>() ?? "SipIntercom.exe";
        if (Uri.TryCreate(file, UriKind.Absolute, out var uri) && !uri.IsFile)
        {
            throw new ConfigException("version.json verweist auf eine Adresse statt auf eine Datei im Ordner.");
        }
        var exe = Path.Combine(folder, file);
        if (!File.Exists(exe)) throw new ConfigException($"{file} fehlt in {folder}.");

        manifest["Sha256"] = Write(exe, policyJson);
        File.WriteAllText(manifestPath, manifest.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) + "\n",
            new UTF8Encoding(false));
        return manifest["Version"]?.GetValue<string>() ?? "";
    }

    private static (long Start, int Length) Locate(Stream stream)
    {
        long tail = Marker.Length + 4;
        if (stream.Length < tail) return (0, -1);
        var end = new byte[tail];
        stream.Position = stream.Length - tail;
        stream.ReadExactly(end);
        if (!end.AsSpan(4).SequenceEqual(Marker)) return (0, -1);
        int length = BinaryPrimitives.ReadInt32LittleEndian(end);
        if (length < 0 || length > MaxLength || length > stream.Length - tail) return (0, -1);
        return (stream.Length - tail - length, length);
    }
}
