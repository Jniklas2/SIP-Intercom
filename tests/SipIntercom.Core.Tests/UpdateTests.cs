using System.Net;
using System.Security.Cryptography;
using System.Text;
using SipIntercom.Core.Updates;

namespace SipIntercom.Core.Tests;

public sealed class UpdateTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sipintercom-update-" + Guid.NewGuid().ToString("N"));

    public UpdateTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Theory]
    [InlineData("1.0.0", "0.9.9")]
    [InlineData("0.10.0", "0.9.0")]
    [InlineData("1.0.0", "1.0.0-beta.2")]
    [InlineData("1.0.0-beta.10", "1.0.0-beta.2")]
    [InlineData("1.0.0-beta", "1.0.0-alpha")]
    [InlineData("1.0.0-beta.1", "1.0.0-beta")]
    [InlineData("1.0.0-rc", "1.0.0-1")]
    public void Newer_versions_compare_greater(string newer, string older)
    {
        Assert.True(AppVersion.Parse(newer) > AppVersion.Parse(older));
        Assert.True(AppVersion.Parse(older) < AppVersion.Parse(newer));
    }

    [Theory]
    [InlineData("0.3.0+abc123", "0.3.0")]
    [InlineData("v0.3.0", "0.3.0")]
    [InlineData("0.3.0.0", "0.3.0")]
    [InlineData("1.2", "1.2.0")]
    public void Build_metadata_and_prefixes_are_ignored(string text, string expected)
    {
        var version = AppVersion.Parse(text);
        Assert.Equal(expected, version.Text);
        Assert.Equal(0, version.CompareTo(AppVersion.Parse(expected)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("1.x.0")]
    [InlineData("1.0.0-")]
    [InlineData("1.0.0.1")]
    public void Invalid_versions_are_rejected(string text) => Assert.False(AppVersion.TryParse(text, out _));

    [Theory]
    [InlineData(@"\\server\share\SipIntercom", true)]
    [InlineData(@"C:\Updates", true)]
    [InlineData("http://intranet/sipintercom/", true)]
    [InlineData("https://intranet/sipintercom/version.json", true)]
    [InlineData("file:///C:/Updates", true)]
    [InlineData("ftp://intranet/x", false)]
    [InlineData("updates", false)]
    [InlineData("", false)]
    public void Source_validation(string source, bool valid) => Assert.Equal(valid, UpdateSource.IsValid(source));

    [Fact]
    public void Config_rejects_invalid_update_source()
    {
        var config = new IntercomConfig { Sip = { Server = "pbx", Username = "620" }, Update = { Source = "updates" } };
        var ex = Assert.Throws<ConfigException>(config.Validate);
        Assert.Contains("Update.Source", ex.Message);

        config.Update.Source = @"\\server\share";
        config.Validate();
    }

    [Fact]
    public void Update_settings_survive_save_and_load()
    {
        var path = Path.Combine(_dir, "appsettings.json");
        var config = new IntercomConfig { Update = { Source = @"\\server\freigabe\SipIntercom", CheckIntervalHours = 12 } };
        ConfigStore.Save(config, path);

        var reread = IntercomConfig.Load(path, validate: false);
        Assert.Equal(@"\\server\freigabe\SipIntercom", reread.Update.Source);
        Assert.Equal(12, reread.Update.CheckIntervalHours);
    }

    [Fact]
    public void Manifest_requires_version_and_hash()
    {
        Assert.Throws<UpdateException>(() => UpdateManifest.Parse("{ \"Version\": \"1.0.0\" }"));
        Assert.Throws<UpdateException>(() => UpdateManifest.Parse("{ \"Version\": \"x\", \"Sha256\": \"" + new string('a', 64) + "\" }"));
        Assert.Throws<UpdateException>(() => UpdateManifest.Parse("kein json"));

        var m = UpdateManifest.Parse("{ \"version\": \"1.2.0\", \"sha256\": \"" + new string('A', 64) + "\" }");
        Assert.Equal("SipIntercom.exe", m.File);
        Assert.Equal(new string('a', 64), m.Sha256);
    }

    [Fact]
    public void Manifest_with_android_app()
    {
        var exe = new string('a', 64);
        var apk = new string('B', 64);
        var m = UpdateManifest.Parse("{ \"Version\": \"1.2.0\", \"Sha256\": \"" + exe + "\", \"AndroidFile\": \"SipIntercom.apk\", \"AndroidSha256\": \"" + apk + "\" }");
        Assert.True(m.HasAndroid);
        var android = m.ForAndroid();
        Assert.Equal("SipIntercom.apk", android.File);
        Assert.Equal(new string('b', 64), android.Sha256);
        Assert.Equal("1.2.0", android.Version);

        var withoutApk = UpdateManifest.Parse("{ \"Version\": \"1.2.0\", \"Sha256\": \"" + exe + "\" }");
        Assert.False(withoutApk.HasAndroid);
        Assert.Throws<UpdateException>(() => withoutApk.ForAndroid());
        Assert.Throws<UpdateException>(() => UpdateManifest.Parse("{ \"Version\": \"1.2.0\", \"Sha256\": \"" + exe + "\", \"AndroidFile\": \"x.apk\" }"));
    }

    private (byte[] Exe, string Manifest) Publish(string version, string? hash = null)
    {
        var exe = Encoding.UTF8.GetBytes("neue exe " + version + new string('x', 200_000));
        hash ??= Convert.ToHexStringLower(SHA256.HashData(exe));
        var manifest = $$"""{ "Version": "{{version}}", "File": "SipIntercom.exe", "Sha256": "{{hash}}" }""";
        return (exe, manifest);
    }

    [Fact]
    public async Task Folder_source_offers_newer_version_and_downloads_it()
    {
        var share = Directory.CreateDirectory(Path.Combine(_dir, "share")).FullName;
        var (exe, manifest) = Publish("0.4.0");
        File.WriteAllText(Path.Combine(share, "version.json"), manifest);
        File.WriteAllBytes(Path.Combine(share, "SipIntercom.exe"), exe);

        var source = new UpdateSource(share);
        var sameExe = await UpdateSource.HashFileAsync(Path.Combine(share, "SipIntercom.exe"));
        Assert.Null(await source.CheckAsync(sameExe));
        Assert.Null(await source.CheckAsync(sameExe.ToUpperInvariant()));
        var offer = await source.CheckAsync(new string('1', 64)); // any other build, even with the same or a higher version

        Assert.NotNull(offer);

        var target = Path.Combine(_dir, "SipIntercom.exe.new");
        await source.DownloadAsync(offer, target);
        Assert.Equal(exe, File.ReadAllBytes(target));
        Assert.False(File.Exists(target + ".part"));
    }

    [Fact]
    public async Task Download_with_wrong_hash_leaves_no_file()
    {
        var share = Directory.CreateDirectory(Path.Combine(_dir, "share")).FullName;
        var (exe, manifest) = Publish("0.4.0", hash: new string('0', 64));
        File.WriteAllText(Path.Combine(share, "version.json"), manifest);
        File.WriteAllBytes(Path.Combine(share, "SipIntercom.exe"), exe);

        var source = new UpdateSource(Path.Combine(share, "version.json"));
        var offer = await source.CheckAsync(new string('1', 64));
        var target = Path.Combine(_dir, "SipIntercom.exe.new");
        var ex = await Assert.ThrowsAsync<UpdateException>(() => source.DownloadAsync(offer!, target));
        Assert.Contains("Prüfsumme", ex.Message);
        Assert.False(File.Exists(target));
        Assert.False(File.Exists(target + ".part"));
    }

    [Fact]
    public async Task Missing_share_gives_readable_error()
    {
        var source = new UpdateSource(Path.Combine(_dir, "gibt-es-nicht"));
        var ex = await Assert.ThrowsAsync<UpdateException>(() => source.CheckAsync(new string('1', 64)));
        Assert.Contains("version.json", ex.Message);
    }

    [Fact]
    public async Task Http_source_resolves_files_relative_to_the_manifest()
    {
        var (exe, manifest) = Publish("1.0.0");
        var handler = new FakeHandler(new Dictionary<string, byte[]>
        {
            ["http://intranet/sip/version.json"] = Encoding.UTF8.GetBytes(manifest),
            ["http://intranet/sip/SipIntercom.exe"] = exe,
        });

        var source = new UpdateSource("http://intranet/sip", handler);
        Assert.Equal("http://intranet/sip/version.json", source.ManifestLocation);
        var offer = await source.CheckAsync(new string('1', 64));
        Assert.NotNull(offer);

        var target = Path.Combine(_dir, "SipIntercom.exe.new");
        await source.DownloadAsync(offer, target);
        Assert.Equal(exe, File.ReadAllBytes(target));
    }

    [Fact]
    public async Task Http_error_gives_readable_error()
    {
        var source = new UpdateSource("http://intranet/sip/", new FakeHandler(new Dictionary<string, byte[]>()));
        var ex = await Assert.ThrowsAsync<UpdateException>(() => source.CheckAsync(new string('1', 64)));
        Assert.Contains("http://intranet/sip/version.json", ex.Message);
    }

    private sealed class FakeHandler(Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(files.TryGetValue(request.RequestUri!.AbsoluteUri, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
