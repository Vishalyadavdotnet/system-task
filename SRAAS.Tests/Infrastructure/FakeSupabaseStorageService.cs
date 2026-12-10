using System.Collections.Concurrent;
using SRAAS.Api.Services;

namespace SRAAS.Tests.Infrastructure;

public class FakeSupabaseStorageService : ISupabaseStorageService
{
    public ConcurrentDictionary<string, byte[]> StoredObjects { get; } = new();

    public bool IsConfigured => true;

    public async Task<(bool Success, string? Error)> UploadAsync(
        string storageKey,
        Stream content,
        string contentType,
        CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        await content.CopyToAsync(ms, ct);
        StoredObjects[storageKey.TrimStart('/')] = ms.ToArray();
        return (true, null);
    }

    public Task<string?> CreateSignedUrlAsync(
        string storageKey,
        int expiresInSeconds = 900,
        CancellationToken ct = default)
    {
        if (!StoredObjects.ContainsKey(storageKey.TrimStart('/')))
            return Task.FromResult<string?>(null);

        return Task.FromResult<string?>($"https://storage.test.local/signed/{storageKey}?exp={expiresInSeconds}");
    }

    public Task<bool> DeleteBatchAsync(IReadOnlyList<string> storageKeys, CancellationToken ct = default)
    {
        foreach (var k in storageKeys)
            StoredObjects.TryRemove(k.TrimStart('/'), out _);
        return Task.FromResult(true);
    }

    public Task<bool> EmptyBucketAsync(CancellationToken ct = default)
    {
        StoredObjects.Clear();
        return Task.FromResult(true);
    }
}
