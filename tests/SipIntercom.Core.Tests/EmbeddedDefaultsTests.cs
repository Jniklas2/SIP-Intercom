using System.Security.Cryptography;
using System.Text.Json.Nodes;
using SipIntercom.Core;
using SipIntercom.Core.Updates;

namespace SipIntercom.Core.Tests;

public sealed class EmbeddedDefaultsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("sipintercom-stamp").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private const string Policy = """{ "Defaults": { "Sip": { "Server": "10.0.0.5" }, "Update": { "Source": "https://update.example/" } } }""";

    private string Exe(byte[]? content = null)
    {
        var path = Path.Combine(_folder, "SipIntercom.exe");
        File.WriteAllBytes(path, content ?? [0x4D, 0x5A, 1, 2, 3, 4, 5]);
        return path;
    }

    [Fact]
    public void Plain_exe_has_none()
    {
        Assert.Null(EmbeddedDefaults.Read(Exe()));
    }

    [Fact]
    public void Stamped_settings_are_read_and_apply()
    {
        var exe = Exe();
        EmbeddedDefaults.Write(exe, Policy);
        Assert.Equal(Policy, EmbeddedDefaults.Read(exe));
        var config = EmbeddedDefaults.Load(exe).Apply((string?)null);
        Assert.Equal("10.0.0.5", config.Sip.Server);
        Assert.Equal("https://update.example/", config.Update.Source);
    }

    [Fact]
    public void Stamping_again_replaces_and_null_restores_the_original()
    {
        var original = new byte[] { 0x4D, 0x5A, 9, 8, 7 };
        var exe = Exe(original);
        EmbeddedDefaults.Write(exe, Policy);
        EmbeddedDefaults.Write(exe, """{ "Defaults": { "Sip": { "Server": "10.0.0.6" } } }""");
        Assert.Contains("10.0.0.6", EmbeddedDefaults.Read(exe));
        Assert.DoesNotContain("10.0.0.5", File.ReadAllText(exe));
        EmbeddedDefaults.Write(exe, null);
        Assert.Equal(original, File.ReadAllBytes(exe));
    }

    [Fact]
    public void Invalid_settings_are_refused()
    {
        var exe = Exe();
        Assert.Throws<ConfigException>(() => EmbeddedDefaults.Write(exe, "{ kaputt"));
        Assert.Null(EmbeddedDefaults.Read(exe));
    }

    [Fact]
    public void Update_folder_gets_the_new_hash_and_keeps_the_apk()
    {
        var exe = Exe();
        var apkHash = new string('a', 64);
        File.WriteAllText(Path.Combine(_folder, "version.json"),
            $$"""{"Version":"0.4.7","File":"SipIntercom.exe","Sha256":"{{new string('0', 64)}}","AndroidFile":"SipIntercom.apk","AndroidSha256":"{{apkHash}}"}""");

        Assert.Equal("0.4.7", EmbeddedDefaults.StampUpdateFolder(_folder, Policy));

        var manifest = UpdateManifest.Parse(File.ReadAllText(Path.Combine(_folder, "version.json")));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(exe))), manifest.Sha256);
        Assert.Equal(apkHash, manifest.AndroidSha256);
        Assert.NotNull(EmbeddedDefaults.Read(exe));
    }

    [Fact]
    public void Update_folder_without_version_json_is_refused()
    {
        Exe();
        Assert.Throws<ConfigException>(() => EmbeddedDefaults.StampUpdateFolder(_folder, Policy));
    }
}
