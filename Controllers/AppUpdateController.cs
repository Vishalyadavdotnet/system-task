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

            // Serve APK via this backend's proxy route so APK never exposes upstream repo URL
            var scheme = Request.Headers["X-Forwarded-Proto"].FirstOrDefault() ?? Request.Scheme;
            var host = Request.Headers["X-Forwarded-Host"].FirstOrDefault() ?? Request.Host.Value;
            var proxiedApkUrl = $"{scheme}://{host}/api/app/latest.apk";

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
            Response.RegisterForDispose(resp);
            return File(stream, "application/vnd.android.package-archive", "app-update.apk", enableRangeProcessing: false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to proxy APK download");
            return StatusCode(StatusCodes.Status502BadGateway, new { message = "APK download failed." });
        }
    }
}
