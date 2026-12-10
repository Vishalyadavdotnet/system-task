using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SRAAS.Api.Data;
using SRAAS.Api.DTOs;
using SRAAS.Api.Entities;
using SRAAS.Api.Services;
using System.IO.Compression;

namespace SRAAS.Api.Controllers;

[ApiController]
[Route("api/files")]
[Authorize]
public class FilesController : ControllerBase
{
    private readonly SraasDbContext _db;
    private readonly IAuditService _audit;
    private readonly ISupabaseStorageService _storage;
    private readonly IStorageRetentionService _retention;
    private readonly ILogger<FilesController> _logger;

    // Allowed MIME types — validated server-side via magic bytes
    private static readonly HashSet<string> AllowedMimeTypes = new()
    {
        "image/jpeg", "image/png", "image/gif", "image/webp",
        "application/pdf",
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document"
    };

    private const int MaxFileSizeKb = 10 * 1024; // 10 MB

    public FilesController(
        SraasDbContext db,
        IAuditService audit,
        ISupabaseStorageService storage,
        IStorageRetentionService retention,
        ILogger<FilesController> logger)
    {
        _db = db;
        _audit = audit;
        _storage = storage;
        _retention = retention;
        _logger = logger;
    }

    /// <summary>
    /// POST /api/files/upload?messageId={messageId} — Bearer. Upload an attachment.
    /// Server-side MIME type validation using magic bytes.
    /// </summary>
    [HttpPost("upload")]
    public async Task<IActionResult> UploadFile(IFormFile file, [FromQuery] Guid messageId)
    {
        var (memberId, orgId, role) = GetCurrentUser();

        if (file == null || file.Length == 0)
            return BadRequest(new { message = "Empty file." });

        if (file.Length > MaxFileSizeKb * 1024)
            return BadRequest(new { message = "File too large. Maximum is 10 MB." });

        // Verify target message belongs to this org (and user has channel access if private)
        var targetMessage = await _db.Messages
            .Include(m => m.Channel)
            .FirstOrDefaultAsync(m => m.Id == messageId && m.OrgId == orgId && !m.IsDeleted);
        if (targetMessage == null)
            return NotFound(new { message = "Target message not found in your organisation." });

        if (targetMessage.Channel.IsPrivate && !string.Equals(role, "admin", StringComparison.OrdinalIgnoreCase))
        {
            var isMember = await _db.ChannelMembers.AnyAsync(cm =>
                cm.ChannelId == targetMessage.ChannelId && cm.OrgMemberId == memberId);
            if (!isMember) return Forbid();
        }

        // Read magic bytes for real MIME type detection
        using var stream = file.OpenReadStream();
        var buffer = new byte[12];
        var readLen = await stream.ReadAsync(buffer, 0, Math.Min(12, (int)file.Length));
        var detectedMime = DetectMimeFromBytes(buffer.AsSpan(0, readLen).ToArray());

        if (detectedMime == "application/vnd.openxmlformats-officedocument.wordprocessingml.document")
        {
            stream.Position = 0;
            if (!IsValidDocxArchive(stream))
                detectedMime = "application/octet-stream";
        }

        if (!AllowedMimeTypes.Contains(detectedMime))
            return BadRequest(new { message = $"File type '{detectedMime}' not allowed." });

        var incomingKb = Math.Max(1, (int)(file.Length / 1024));
        await _retention.EnsureCapacityAsync(incomingKb);

        stream.Position = 0;
        var ext = GetExtensionForMime(detectedMime);
        var storageKey = $"{orgId}/attachments/{Guid.NewGuid()}{ext}";

        var (uploaded, uploadError) = await _storage.UploadAsync(storageKey, stream, detectedMime);
        if (!uploaded)
        {
            _logger.LogWarning("Attachment upload skipped/failed for org {OrgId}: {Error}", orgId, uploadError);
            return StatusCode(StatusCodes.Status507InsufficientStorage, new { message = "Storage upload failed.", detail = uploadError });
        }

        var attachment = new MessageAttachment
        {
            MessageId = messageId,
            OrgId = orgId,
            FileName = file.FileName,
            FileType = detectedMime,
            FileSizeKb = Math.Max(1, (int)(file.Length / 1024)),
            StorageKey = storageKey
        };

        _db.MessageAttachments.Add(attachment);
        await _db.SaveChangesAsync();

        await _audit.LogAsync(orgId, memberId, "file.uploaded",
            "attachment", attachment.Id,
            new { fileName = file.FileName, fileType = detectedMime, sizeKb = attachment.FileSizeKb });

        return Ok(new AttachmentResponse(attachment.Id, attachment.FileName, attachment.FileType, attachment.FileSizeKb));
    }

    /// <summary>
    /// GET /api/files/{id}/url — Bearer. Get a signed download URL for an attachment.
    /// In production this generates a 15-minute S3 pre-signed URL.
    /// </summary>
    [HttpGet("{id:guid}/url")]
    public async Task<IActionResult> GetSignedUrl(Guid id)
    {
        var (memberId, orgId, role) = GetCurrentUser();

        var attachment = await _db.MessageAttachments
            .Include(a => a.Message)
            .ThenInclude(m => m.Channel)
            .FirstOrDefaultAsync(a => a.Id == id && a.OrgId == orgId);

        if (attachment == null) return NotFound();

        if (attachment.Message.Channel.IsPrivate && !string.Equals(role, "admin", StringComparison.OrdinalIgnoreCase))
        {
            var isMember = await _db.ChannelMembers.AnyAsync(cm =>
                cm.ChannelId == attachment.Message.ChannelId && cm.OrgMemberId == memberId);
            if (!isMember) return Forbid();
        }

        var signedUrl = await _storage.CreateSignedUrlAsync(attachment.StorageKey, 900);
        if (string.IsNullOrWhiteSpace(signedUrl))
            return StatusCode(StatusCodes.Status502BadGateway, new { message = "Could not generate signed URL." });

        return Ok(new { url = signedUrl, expiresInMinutes = 15 });
    }

    /// <summary>
    /// GET /api/files/storage-stats — Bearer. Live Supabase storage usage & quota thresholds.
    /// </summary>
    [HttpGet("storage-stats")]
    public async Task<IActionResult> GetStorageStats(CancellationToken ct)
    {
        var orgId = GetCurrentOrgId();
        var stats = await _retention.GetStatsAsync(orgId, ct);
        return Ok(stats);
    }

    /// <summary>
    /// POST /api/files/cleanup?mode=old|all — Bearer (Admin only). Prune oldest or empty org media.
    /// </summary>
    [HttpPost("cleanup")]
    public async Task<IActionResult> CleanupStorage([FromQuery] string mode = "old", CancellationToken ct = default)
    {
        var (memberId, orgId, role) = GetCurrentUser();
        if (!string.Equals(role, "Admin", StringComparison.OrdinalIgnoreCase))
            return Forbid();

        var result = await _retention.CleanupOrgAsync(orgId, mode, ct);
        await _audit.LogAsync(orgId, memberId, "storage.cleanup",
            "storage", null,
            new { mode, deletedFiles = result.DeletedFiles, freedKb = result.FreedKb });

        return Ok(result);
    }

    /// <summary>
    /// Detect MIME type from file magic bytes.
    /// </summary>
    private static string DetectMimeFromBytes(byte[] bytes)
    {
        // JPEG: FF D8 FF
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return "image/jpeg";

        // PNG: 89 50 4E 47
        if (bytes.Length >= 4 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            return "image/png";

        // GIF: 47 49 46
        if (bytes.Length >= 3 && bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46)
            return "image/gif";

        // PDF: 25 50 44 46
        if (bytes.Length >= 4 && bytes[0] == 0x25 && bytes[1] == 0x50 && bytes[2] == 0x44 && bytes[3] == 0x46)
            return "application/pdf";

        // WEBP: 52 49 46 46 ... 57 45 42 50 ("RIFF" .... "WEBP")
        if (bytes.Length >= 12 &&
            bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46 &&
            bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50)
            return "image/webp";

        // DOCX (ZIP-based — verified with IsValidDocxArchive)
        if (bytes.Length >= 4 && bytes[0] == 0x50 && bytes[1] == 0x4B && bytes[2] == 0x03 && bytes[3] == 0x04)
            return "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

        return "application/octet-stream";
    }

    private static bool IsValidDocxArchive(Stream stream)
    {
        try
        {
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            bool hasContentTypes = false;
            bool hasWordFolder = false;
            foreach (var entry in zip.Entries)
            {
                if (string.Equals(entry.FullName, "[Content_Types].xml", StringComparison.OrdinalIgnoreCase))
                    hasContentTypes = true;
                if (entry.FullName.StartsWith("word/", StringComparison.OrdinalIgnoreCase))
                    hasWordFolder = true;
                if (hasContentTypes && hasWordFolder) return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static string GetExtensionForMime(string mime) => mime switch
    {
        "image/jpeg" => ".jpg",
        "image/png" => ".png",
        "image/gif" => ".gif",
        "image/webp" => ".webp",
        "application/pdf" => ".pdf",
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document" => ".docx",
        _ => ".bin"
    };

    private Guid GetCurrentOrgId() => Guid.Parse(User.FindFirst("org_id")?.Value!);

    private (Guid memberId, Guid orgId, string role) GetCurrentUser()
    {
        var memberId = Guid.Parse(User.FindFirst("sub")?.Value!);
        var orgId = Guid.Parse(User.FindFirst("org_id")?.Value!);
        var role = User.FindFirst("role")?.Value ?? "member";
        return (memberId, orgId, role);
    }
}