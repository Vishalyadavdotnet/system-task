using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json;

namespace SRAAS.Api.Controllers;

[ApiController]
[Route("api/app")]
public class AppUpdateController : ControllerBase
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _config;
    private readonly ILogger<AppUpdateController> _logger;

    private const string DefaultVersionUrl =
        "https://raw.githubusercontent.com/Vishalyadavdotnet/system-android-app/main/version.json";
    private const string DefaultApkUrl =
        "https://github.com/Vishalyadavdotnet/system-android-app/releases/download/latest/app-release.apk";

    public AppUpdateController(
        IHttpClientFactory httpClientFactory,
        IConfiguration config,
        ILogger<AppUpdateController> logger)
    {
        _httpClientFactory = httpClientFactory;
        _config = config;
        _logger = logger;
    }

    [HttpGet("version")]
    [AllowAnonymous]
    public async Task<IActionResult> GetLatestVersion(CancellationToken ct)
    {
        var versionUrl = _config["Updater:VersionUrl"] ?? DefaultVersionUrl;
        var client = _httpClientFactory.CreateClient("SupabaseStorage");

        try
        {
            using var resp = await client.GetAsync($"{versionUrl}?t={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}", ct);
            if (!resp.IsSuccessStatusCode)
                return StatusCode(StatusCodes.Status502BadGateway, new { message = "Update metadata unavailable." });

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var versionCode = root.TryGetProperty("versionCode", out var vc) ? vc.GetInt32() : 0;
            var versionName = root.TryGetProperty("versionName", out var vn) ? vn.GetString() : "1.0.0";
            var changelog = root.TryGetProperty("changelog", out var cl) ? cl.GetString() : "";

            // Use configured PublicBaseUrl if set; otherwise Request.Scheme/Host (validated by UseForwardedHeaders, never raw X-Forwarded-Host)
            var configuredBase = _config["Updater:PublicBaseUrl"]?.TrimEnd('/');
            var baseUrl = !string.IsNullOrWhiteSpace(configuredBase)
                ? configuredBase
                : $"{Request.Scheme}://{Request.Host.Value}";
            var proxiedApkUrl = $"{baseUrl}/api/app/latest.apk";

            return Ok(new
            {
                versionCode,
                versionName,
                apkUrl = proxiedApkUrl,
                changelog
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch update metadata");
            return StatusCode(StatusCodes.Status502BadGateway, new { message = "Update check failed." });
        }
    }

    [HttpGet("latest.apk")]
    [AllowAnonymous]
    public async Task<IActionResult> DownloadLatestApk(CancellationToken ct)
    {
        var apkUrl = _config["Updater:ApkUrl"] ?? DefaultApkUrl;
        var client = _httpClientFactory.CreateClient("SupabaseStorage");

        try
        {
            var resp = await client.GetAsync(apkUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                resp.Dispose();
                return StatusCode(StatusCodes.Status502BadGateway, new { message = "APK download unavailable." });
            }

            var stream = await resp.Content.ReadAsStreamAsync(ct);
            var header = new byte[4];
            var read = await stream.ReadAsync(header, 0, 4, ct);
            if (read < 4 || header[0] != 0x50 || header[1] != 0x4B || header[2] != 0x03 || header[3] != 0x04)
            {
                resp.Dispose();
                return StatusCode(StatusCodes.Status502BadGateway, new { message = "Upstream APK failed signature header check." });
            }

            Response.RegisterForDispose(resp);
            var combined = new PrefixedReadStream(header, stream);
            return File(combined, "application/vnd.android.package-archive", "app-update.apk", enableRangeProcessing: false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to proxy APK download");
            return StatusCode(StatusCodes.Status502BadGateway, new { message = "APK download failed." });
        }
    }

    private sealed class PrefixedReadStream : Stream
    {
        private readonly byte[] _prefix;
        private int _prefixOffset;
        private readonly Stream _inner;

        public PrefixedReadStream(byte[] prefix, Stream inner)
        {
            _prefix = prefix;
            _inner = inner;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_prefixOffset < _prefix.Length)
            {
                var toCopy = Math.Min(count, _prefix.Length - _prefixOffset);
                Buffer.BlockCopy(_prefix, _prefixOffset, buffer, offset, toCopy);
                _prefixOffset += toCopy;
                return toCopy;
            }
            return _inner.Read(buffer, offset, count);
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (_prefixOffset < _prefix.Length)
            {
                var toCopy = Math.Min(count, _prefix.Length - _prefixOffset);
                Buffer.BlockCopy(_prefix, _prefixOffset, buffer, offset, toCopy);
                _prefixOffset += toCopy;
                return toCopy;
            }
            return await _inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken);
        }
    }
}
