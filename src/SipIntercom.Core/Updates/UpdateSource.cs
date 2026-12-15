using System.Net;
using System.Net.Http;
using System.Security.Cryptography;

namespace SipIntercom.Core.Updates;

/// <summary>
/// The place new versions are fetched from: a folder (UNC or local path, read with the Windows login of the user)
/// or an http(s) URL (sent with the Windows login too, for intranet servers that require it).
/// Either holds <c>version.json</c> plus the exe it names.
/// </summary>
public sealed class UpdateSource
{
    public const string ManifestName = "version.json";

    private readonly Uri? _manifestUri;
    private readonly string? _manifestPath;
    private readonly HttpMessageHandler? _handler;

    /// <param name="handler">Only for tests; by default the Windows credentials are sent to http(s) sources.</param>
    public UpdateSource(string source, HttpMessageHandler? handler = null)
    {
        if (!IsValid(source)) throw new UpdateException($"Ungültige Update-Quelle '{source}'.");
        _handler = handler;

        var value = source.Trim();
        if (TryGetHttpUri(value, out var uri))
        {
            if (!uri.AbsolutePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                uri = new Uri(uri.AbsoluteUri.TrimEnd('/') + "/" + ManifestName);
            }
            _manifestUri = uri;
        }
        else
        {
            var path = Uri.TryCreate(value, UriKind.Absolute, out var fileUri) && fileUri.IsFile ? fileUri.LocalPath : value;
            _manifestPath = path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? path : Path.Combine(path, ManifestName);
        }
    }

    /// <summary>Location of <c>version.json</c>, for messages and the log.</summary>
    public string ManifestLocation => _manifestUri?.AbsoluteUri ?? _manifestPath!;

    public static bool IsValid(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return false;
        var value = source.Trim();
        if (TryGetHttpUri(value, out _)) return true;
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.IsFile) return true;
        if (value.Contains("://")) return false;
        // Windows paths: \\server\share\… or C:\…; on other systems (tests) a rooted path.
        return value.StartsWith(@"\\", StringComparison.Ordinal) ||
               (value.Length >= 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] is '\\' or '/') ||
               Path.IsPathRooted(value);
    }

    private static bool TryGetHttpUri(string value, out Uri uri) =>
        Uri.TryCreate(value, UriKind.Absolute, out uri!) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    /// <summary>Reads <c>version.json</c>.</summary>
    public async Task<UpdateManifest> ReadManifestAsync(CancellationToken ct = default)
    {
        string json;
        try
        {
            if (_manifestUri != null)
            {
                using var client = CreateClient(TimeSpan.FromSeconds(30));
                json = await client.GetStringAsync(_manifestUri, ct).ConfigureAwait(false);
            }
            else
            {
                json = await File.ReadAllTextAsync(_manifestPath!, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new UpdateException($"{ManifestLocation} konnte nicht gelesen werden: {ex.Message}", ex);
        }
        return UpdateManifest.Parse(json);
    }

    /// <summary>
    /// Returns the manifest if the exe at the source differs from the running one (other SHA-256), otherwise null.
    /// The folder is authoritative: a rebuild with the same version number, or an older version put back, is
    /// installed as well.
    /// </summary>
    public async Task<UpdateManifest?> CheckAsync(string currentSha256, CancellationToken ct = default)
    {
        var manifest = await ReadManifestAsync(ct).ConfigureAwait(false);
        return string.Equals(manifest.Sha256, currentSha256, StringComparison.OrdinalIgnoreCase) ? null : manifest;
    }

    /// <summary>SHA-256 of a file as lower-case hex, as written to <c>version.json</c>.</summary>
    public static async Task<string> HashFileAsync(string path, CancellationToken ct = default)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Copies the exe named in the manifest to <paramref name="destination"/> and checks its SHA-256.
    /// The file only appears under its final name once it is complete and verified.
    /// </summary>
    public async Task DownloadAsync(UpdateManifest manifest, string destination, CancellationToken ct = default)
    {
        var part = destination + ".part";
        try
        {
            byte[] hash;
            await using (var target = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await using var source = await OpenFileAsync(manifest.File, ct).ConfigureAwait(false);
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[81920];
                int read;
                while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    sha.AppendData(buffer, 0, read);
                    await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }
                hash = sha.GetHashAndReset();
            }

            var actual = Convert.ToHexStringLower(hash);
            if (actual != manifest.Sha256)
            {
                throw new UpdateException($"Prüfsumme der neuen Version stimmt nicht (erwartet {manifest.Sha256}, erhalten {actual}).");
            }
            File.Move(part, destination, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new UpdateException($"Herunterladen von {manifest.File} fehlgeschlagen: {ex.Message}", ex);
        }
        finally
        {
            TryDelete(part);
        }
    }

    private async Task<Stream> OpenFileAsync(string file, CancellationToken ct)
    {
        if (TryGetHttpUri(file, out var absolute) || _manifestUri != null)
        {
            var uri = absolute ?? new Uri(_manifestUri!, file);
            var client = CreateClient(TimeSpan.FromMinutes(10));
            var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            return new OwningStream(stream, response, client);
        }

        var path = Path.IsPathRooted(file) ? file : Path.Combine(Path.GetDirectoryName(_manifestPath!)!, file);
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
    }

    private HttpClient CreateClient(TimeSpan timeout)
    {
        var handler = _handler ?? new HttpClientHandler { UseDefaultCredentials = true, Credentials = CredentialCache.DefaultCredentials };
        return new HttpClient(handler, disposeHandler: _handler == null) { Timeout = timeout };
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>Response stream that also disposes the response and the client.</summary>
    private sealed class OwningStream(Stream inner, IDisposable response, IDisposable client) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => inner.ReadAsync(buffer, ct);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                response.Dispose();
                client.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
