using Microsoft.EntityFrameworkCore;
using SRAAS.Api.Data;

namespace SRAAS.Api.Services;

public record StorageStatsDto(
    long UsedKb,
    long LimitKb,
    long HighWatermarkKb,
    long TargetWatermarkKb,
    double UsedPercent,
    int TotalFiles,
    DateTime? OldestFileAt);

public record StorageCleanupResult(
    int DeletedFiles,
    long FreedKb,
    long RemainingUsedKb);

public interface IStorageRetentionService
{
    Task<int> EnsureCapacityAsync(int incomingFileKb, CancellationToken ct = default);
    Task<StorageStatsDto> GetStatsAsync(Guid orgId, CancellationToken ct = default);
    Task<StorageCleanupResult> CleanupOrgAsync(Guid orgId, string mode, CancellationToken ct = default);
}

public class StorageRetentionService : IStorageRetentionService
{
    private static readonly SemaphoreSlim _pruneLock = new(1, 1);

    private readonly SraasDbContext _db;
    private readonly ISupabaseStorageService _storage;
    private readonly ILogger<StorageRetentionService> _logger;
    private readonly long _limitKb;
    private readonly long _highWatermarkKb;
    private readonly long _targetWatermarkKb;

    public StorageRetentionService(
        SraasDbContext db,
        ISupabaseStorageService storage,
        IConfiguration config,
        ILogger<StorageRetentionService> logger)
    {
        _db = db;
        _storage = storage;
        _logger = logger;

        var quotaMb = config.GetValue<long?>("Supabase:QuotaLimitMb") ?? 1024L;
        _limitKb = Math.Max(1024L, quotaMb * 1024L);
        _highWatermarkKb = (long)(_limitKb * 0.90);
        _targetWatermarkKb = (long)(_limitKb * 0.70);
    }

    public async Task<int> EnsureCapacityAsync(int incomingFileKb, CancellationToken ct = default)
    {
        var currentTotalKb = await _db.MessageAttachments.SumAsync(a => (long)(a.FileSizeKb ?? 1), ct);
        if (currentTotalKb + incomingFileKb < _highWatermarkKb)
            return 0;

        await _pruneLock.WaitAsync(ct);
        try
        {
            currentTotalKb = await _db.MessageAttachments.SumAsync(a => (long)(a.FileSizeKb ?? 1), ct);
            if (currentTotalKb + incomingFileKb < _highWatermarkKb)
                return 0;

            var needToFreeKb = (currentTotalKb + incomingFileKb) - _targetWatermarkKb;
            var candidates = await _db.MessageAttachments
                .OrderBy(a => a.CreatedAt)
                .Take(200)
                .ToListAsync(ct);

            var toDelete = new List<Entities.MessageAttachment>();
            long freedKb = 0;
            foreach (var item in candidates)
            {
                if (freedKb >= needToFreeKb) break;
                toDelete.Add(item);
                freedKb += item.FileSizeKb ?? 1;
            }

            if (toDelete.Count == 0) return 0;

            foreach (var chunk in toDelete.Chunk(50))
            {
                var keys = chunk.Select(x => x.StorageKey).ToArray();
                await _storage.DeleteBatchAsync(keys, ct);
            }

            _db.MessageAttachments.RemoveRange(toDelete);
            await _db.SaveChangesAsync(ct);

            _logger.LogInformation(
                "🧹 [STORAGE AUTO-PRUNE] Deleted {Count} oldest media files ({FreedKb} KB freed). Bucket now ~{RemainingKb} KB / {LimitKb} KB",
                toDelete.Count, freedKb, Math.Max(0, currentTotalKb - freedKb), _limitKb);

            return toDelete.Count;
        }
        finally
        {
            _pruneLock.Release();
        }
    }

    public async Task<StorageStatsDto> GetStatsAsync(Guid orgId, CancellationToken ct = default)
    {
        // Bucket quota is shared across the project, so measure global used KB alongside org count
        var globalUsedKb = await _db.MessageAttachments.SumAsync(a => (long)(a.FileSizeKb ?? 1), ct);
        var orgFiles = await _db.MessageAttachments.CountAsync(a => a.OrgId == orgId, ct);
        var oldest = await _db.MessageAttachments
            .Where(a => a.OrgId == orgId)
            .OrderBy(a => a.CreatedAt)
            .Select(a => (DateTime?)a.CreatedAt)
            .FirstOrDefaultAsync(ct);

        var pct = Math.Round(Math.Min(100.0, (double)globalUsedKb / _limitKb * 100.0), 1);
        return new StorageStatsDto(
            UsedKb: globalUsedKb,
            LimitKb: _limitKb,
            HighWatermarkKb: _highWatermarkKb,
            TargetWatermarkKb: _targetWatermarkKb,
            UsedPercent: pct,
            TotalFiles: orgFiles,
            OldestFileAt: oldest);
    }

    public async Task<StorageCleanupResult> CleanupOrgAsync(Guid orgId, string mode, CancellationToken ct = default)
    {
        await _pruneLock.WaitAsync(ct);
        try
        {
            var isAll = string.Equals(mode, "all", StringComparison.OrdinalIgnoreCase);
            var query = _db.MessageAttachments
                .Where(a => a.OrgId == orgId)
                .OrderBy(a => a.CreatedAt);

            var allOrgAttachments = await query.ToListAsync(ct);
            if (allOrgAttachments.Count == 0)
            {
                var usedEmpty = await _db.MessageAttachments.SumAsync(a => (long)(a.FileSizeKb ?? 1), ct);
                return new StorageCleanupResult(0, 0, usedEmpty);
            }

            List<Entities.MessageAttachment> toDelete;
            if (isAll)
            {
                toDelete = allOrgAttachments;
            }
            else
            {
                var cutoff = DateTime.UtcNow.AddDays(-7);
                toDelete = allOrgAttachments.Where(a => a.CreatedAt <= cutoff).ToList();
                if (toDelete.Count == 0)
                {
                    var halfCount = Math.Max(1, allOrgAttachments.Count / 2);
                    toDelete = allOrgAttachments.Take(halfCount).ToList();
                }
            }

            foreach (var chunk in toDelete.Chunk(50))
            {
                await _storage.DeleteBatchAsync(chunk.Select(x => x.StorageKey).ToArray(), ct);
            }

            var freedKb = toDelete.Sum(x => (long)(x.FileSizeKb ?? 1));
            _db.MessageAttachments.RemoveRange(toDelete);
            await _db.SaveChangesAsync(ct);

            var remainingKb = await _db.MessageAttachments.SumAsync(a => (long)(a.FileSizeKb ?? 1), ct);
            _logger.LogInformation("🧹 [ADMIN CLEANUP] Mode={Mode} | Deleted {Count} files | Freed {FreedKb} KB",
                mode, toDelete.Count, freedKb);

            return new StorageCleanupResult(toDelete.Count, freedKb, remainingKb);
        }
        finally
        {
            _pruneLock.Release();
        }
    }
}
