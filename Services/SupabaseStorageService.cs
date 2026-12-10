using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace SRAAS.Api.Services;

public interface ISupabaseStorageService
{
    bool IsConfigured { get; }
    Task<(bool Success, string? Error)> UploadAsync(string storageKey, Stream content, string contentType, CancellationToken ct = default);
    Task<string?> CreateSignedUrlAsync(string storageKey, int expiresInSeconds = 900, CancellationToken ct = default);
    Task<bool> DeleteBatchAsync(IReadOnlyList<string> storageKeys, CancellationToken ct = default);
    Task<bool> EmptyBucketAsync(CancellationToken ct = default);
}

public class SupabaseStorageService : ISupabaseStorageService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<SupabaseStorageService> _logger;
    private readonly string _baseUrl;
    private readonly string _serviceKey;
    private readonly string _bucket;

    public SupabaseStorageService(
        IHttpClientFactory httpClientFactory,
        IConfiguration config,
        ILogger<SupabaseStorageService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _baseUrl = (config["Supabase:Url"] ?? "").TrimEnd('/');
        _serviceKey = config["Supabase:ServiceKey"] ?? "";
        _bucket = string.IsNullOrWhiteSpace(config["Supabase:Bucket"]) ? "whatsapp-media" : config["Supabase:Bucket"]!;
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_baseUrl) && !string.IsNullOrWhiteSpace(_serviceKey);

    public async Task<(bool Success, string? Error)> UploadAsync(
        string storageKey,
        Stream content,
        string contentType,
        CancellationToken ct = default)
    {
        if (!IsConfigured)
            return (false, "Supabase Storage is not configured.");

        var url = $"{_baseUrl}/storage/v1/object/{_bucket}/{storageKey.TrimStart('/')}";
        var client = _httpClientFactory.CreateClient("SupabaseStorage");

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Add("apikey", _serviceKey);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _serviceKey);
        request.Headers.Add("x-upsert", "true");

        var streamContent = new StreamContent(content);
        streamContent.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        request.Content = streamContent;

        try
        {
            using var response = await client.SendAsync(request, ct);
            if (response.IsSuccessStatusCode)
                return (true, null);

            var body = await response.Content.ReadAsStringAsync(ct);
            _logger.LogWarning("Supabase Storage upload failed ({StatusCode}): {Body}", (int)response.StatusCode, body);
            return (false, $"Storage returned {(int)response.StatusCode}");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Supabase Storage upload exception for {StorageKey}", storageKey);
            return (false, ex.Message);
        }
    }

    public async Task<string?> CreateSignedUrlAsync(
        string storageKey,
        int expiresInSeconds = 900,
        CancellationToken ct = default)
    {
        if (!IsConfigured)
            return null;

        var url = $"{_baseUrl}/storage/v1/object/sign/{_bucket}/{storageKey.TrimStart('/')}";
        var client = _httpClientFactory.CreateClient("SupabaseStorage");

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Add("apikey", _serviceKey);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _serviceKey);
        request.Content = new StringContent(
            JsonSerializer.Serialize(new { expiresIn = expiresInSeconds }),
            Encoding.UTF8,
            "application/json");

        try
        {
            using var response = await client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                var err = await response.Content.ReadAsStringAsync(ct);
                _logger.LogWarning("Supabase signed URL failed ({StatusCode}): {Body}", (int)response.StatusCode, err);
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("signedURL", out var signedEl))
            {
                var signedPath = signedEl.GetString();
                if (string.IsNullOrWhiteSpace(signedPath)) return null;
                if (signedPath.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    return signedPath;
                if (signedPath.StartsWith("/object/", StringComparison.OrdinalIgnoreCase))
                    return $"{_baseUrl}/storage/v1{signedPath}";
                return $"{_baseUrl}/storage/v1/{signedPath.TrimStart('/')}";
            }
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Supabase signed URL exception for {StorageKey}", storageKey);
            return null;
        }
    }

    public async Task<bool> DeleteBatchAsync(IReadOnlyList<string> storageKeys, CancellationToken ct = default)
    {
        if (!IsConfigured || storageKeys.Count == 0)
            return false;

        var url = $"{_baseUrl}/storage/v1/object/{_bucket}";
        var client = _httpClientFactory.CreateClient("SupabaseStorage");
        var cleanedKeys = storageKeys
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Select(k => k.TrimStart('/'))
            .ToArray();
        if (cleanedKeys.Length == 0) return true;

        using var request = new HttpRequestMessage(HttpMethod.Delete, url);
        request.Headers.Add("apikey", _serviceKey);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _serviceKey);
        request.Content = new StringContent(
            JsonSerializer.Serialize(new { prefixes = cleanedKeys }),
            Encoding.UTF8,
            "application/json");

        try
        {
            using var response = await client.SendAsync(request, ct);
            if (response.IsSuccessStatusCode)
                return true;

            var body = await response.Content.ReadAsStringAsync(ct);
            _logger.LogWarning("Supabase batch delete failed ({StatusCode}): {Body}", (int)response.StatusCode, body);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Supabase batch delete exception for {Count} objects", cleanedKeys.Length);
            return false;
        }
    }

    public async Task<bool> EmptyBucketAsync(CancellationToken ct = default)
    {
        if (!IsConfigured)
            return false;

        var url = $"{_baseUrl}/storage/v1/bucket/{_bucket}/empty";
        var client = _httpClientFactory.CreateClient("SupabaseStorage");

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Add("apikey", _serviceKey);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _serviceKey);

        try
        {
            using var response = await client.SendAsync(request, ct);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Supabase empty bucket exception");
            return false;
        }
    }
}
