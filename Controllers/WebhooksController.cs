using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SRAAS.Api.Data;
using SRAAS.Api.Entities;
using SRAAS.Api.Enums;
using SRAAS.Api.Services;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SRAAS.Api.Controllers;

[ApiController]
[Route("api/webhooks")]
public class WebhooksController : ControllerBase
{
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> _orgSyncLocks = new();
    private static readonly Regex UnreadBannerRegex = new(@"^\d+\s+unread\s+messages?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NoiseFragmentRegex = new(
        @"^(\d+\s+unread\s+messages?|\d+\s+pages?|PDF|\d+(?:\.\d+)?\s*(?:B|KB|MB|GB)|\d+\s*(?:sec|secs|min|mins|hr|hrs)|last\s+seen\s+.+|monday|tuesday|wednesday|thursday|friday|saturday|sunday|today|yesterday|status|you|•)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private readonly SraasDbContext _db;
    private readonly ILogger<WebhooksController> _logger;
    private readonly IConfiguration _config;
    private readonly ISupabaseStorageService _storage;
    private readonly IStorageRetentionService _retention;

    private static readonly HashSet<string> AllowedMediaMimes = new()
    {
        "image/jpeg", "image/png", "image/gif", "image/webp", "application/pdf"
    };

    public WebhooksController(
        SraasDbContext db,
        ILogger<WebhooksController> logger,
        IConfiguration config,
        ISupabaseStorageService storage,
        IStorageRetentionService retention)
    {
        _db = db;
        _logger = logger;
        _config = config;
        _storage = storage;
        _retention = retention;
    }

    public class SyncMessageDto
    {
        [JsonPropertyName("chat")]
        public string Chat { get; set; } = string.Empty;

        [JsonPropertyName("sender")]
        public string Sender { get; set; } = string.Empty;

        [JsonPropertyName("message")]
        public string Message { get; set; } = string.Empty;

        [JsonPropertyName("time")]
        public long Time { get; set; }

        [JsonPropertyName("is_outgoing")]
        public bool IsOutgoing { get; set; } = false;

        [JsonPropertyName("reply_to_content")]
        public string? ReplyToContent { get; set; }

        [JsonPropertyName("platform")]
        public string? Platform { get; set; }
    }

    public class SyncRequestDto
    {
        [JsonPropertyName("org_slug")]
        public string? OrgSlug { get; set; }

        [JsonPropertyName("platform")]
        public string? Platform { get; set; }

        [JsonPropertyName("device_id")]
        public string? DeviceId { get; set; }

        [JsonPropertyName("device_name")]
        public string? DeviceName { get; set; }

        [JsonPropertyName("messages")]
        public List<SyncMessageDto> Messages { get; set; } = new();
    }

    private static string ResolvePlatformAppName(string? rawPlatform)
    {
        var p = (rawPlatform ?? "").Trim().ToLowerInvariant();
        return p switch
        {
            "instagram" or "ig" => "Instagram",
            "snapchat" or "snap" => "Snapchat",
            "facebook" or "messenger" or "fb" => "Facebook",
            _ => "WhatsApp",
        };
    }

    [HttpPost("whatsapp/sync")]
    [HttpPost("sync")]
    [AllowAnonymous]
    public async Task<IActionResult> SyncWhatsAppMessages([FromBody] SyncRequestDto request, [FromHeader(Name = "x-api-key")] string? apiKey)
    {
        _logger.LogInformation("==============================================");
        _logger.LogInformation("🔥 [WEBHOOK HIT] Request received at whatsapp/sync");

        if (request.Messages == null || !request.Messages.Any())
        {
            _logger.LogInformation("⚠️ [WEBHOOK INFO] Payload received, but no messages to sync.");
            return Ok(new { message = "No messages to sync." });
        }

        var (org, authError) = await ResolveAndAuthorizeOrgAsync(request.OrgSlug, apiKey);
        if (authError != null) return authError;

        _logger.LogInformation("✅ [WEBHOOK ACCEPTED] Received {Count} messages. OrgSlug: {OrgSlug}", request.Messages.Count, org!.Slug);

        // Find or create the App + process messages under per-org lock to prevent race-condition duplicates
        var orgLock = _orgSyncLocks.GetOrAdd(org.Id, _ => new SemaphoreSlim(1, 1));
        await orgLock.WaitAsync();
        int addedCount = 0;

        try
        {
            var appCache = new Dictionary<string, App>(StringComparer.OrdinalIgnoreCase);
            var deviceId = await ResolveOrUpsertDeviceAsync(org.Id, request.DeviceId, request.DeviceName);
            var seenInBatch = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var msg in request.Messages)
            {
                var appName = ResolvePlatformAppName(msg.Platform ?? request.Platform);
                if (!appCache.TryGetValue(appName, out var app))
                {
                    if (appName == "WhatsApp")
                    {
                        app = await _db.Apps.FirstOrDefaultAsync(a => a.OrgId == org.Id && (a.Name == "WhatsApp" || a.Name == "WhatsApp Interceptor"));
                        if (app != null && app.Name == "WhatsApp Interceptor")
                        {
                            app.Name = "WhatsApp";
                            await _db.SaveChangesAsync();
                        }
                    }
                    else
                    {
                        app = await _db.Apps.FirstOrDefaultAsync(a => a.OrgId == org.Id && a.Name.ToLower() == appName.ToLower());
                    }

                    if (app == null)
                    {
                        app = new App
                        {
                            OrgId = org.Id,
                            Name = appName,
                            AppType = AppTypeEnum.Chat
                        };
                        _db.Apps.Add(app);
                        await _db.SaveChangesAsync();
                        _logger.LogInformation("🆕 Created new App: {AppName}", appName);
                    }
                    appCache[appName] = app;
                }

                // Normalize chat name to prevent duplicate channels
                var chatName = (msg.Chat ?? "Unknown").Trim();
                var senderName = (msg.Sender ?? "Unknown").Trim();
                var messageContent = (msg.Message ?? "").Trim();

                if (string.IsNullOrEmpty(messageContent) || UnreadBannerRegex.IsMatch(messageContent) || NoiseFragmentRegex.IsMatch(messageContent)) continue;

                var batchKey = $"{appName}||{chatName}||{messageContent}";
                if (!seenInBatch.Add(batchKey))
                {
                    _logger.LogInformation("⏭️ Skipped duplicate within batch.");
                    continue;
                }

                _logger.LogInformation("📩 Processing message for Chat: '{Chat}', Sender: '{Sender}'", chatName, senderName);

                // Find channel scoped to app + device — pick the OLDEST one if duplicates exist
                var channel = await _db.Channels
                    .Where(c => c.AppId == app.Id && c.DeviceId == deviceId && c.Name != null && c.Name.ToLower() == chatName.ToLower())
                    .OrderBy(c => c.CreatedAt)
                    .FirstOrDefaultAsync();

                if (channel == null)
                {
                    channel = new Channel
                    {
                        AppId = app.Id,
                        OrgId = org.Id,
                        DeviceId = deviceId,
                        Name = chatName,
                        ChannelType = ChannelTypeEnum.General
                    };
                    _db.Channels.Add(channel);
                    await _db.SaveChangesAsync();
                    _logger.LogInformation("🆕 Created new Channel: '{Chat}' (DeviceId: {DeviceId})", chatName, deviceId);
                }

                // Create timestamp
                var msgTime = DateTimeOffset.FromUnixTimeMilliseconds(msg.Time).UtcDateTime;

                // Duplicate check: search across ALL channels with same chat name within 2 min window
                var allChannelIds = await _db.Channels
                    .Where(c => c.AppId == app.Id && c.Name != null && c.Name.ToLower() == chatName.ToLower())
                    .Select(c => c.Id)
                    .ToListAsync();

                var timeMin = msgTime.AddMinutes(-2);
                var timeMax = msgTime.AddMinutes(2);
                var exists = await _db.Messages.AnyAsync(m =>
                    allChannelIds.Contains(m.ChannelId) &&
                    m.Content == messageContent &&
                    ((m.CreatedAt >= timeMin && m.CreatedAt <= timeMax) ||
                     (m.CreatedAt.Hour == msgTime.Hour && m.CreatedAt.Minute == msgTime.Minute)));

                if (!exists)
                {
                    // Resolve sender_id using is_outgoing flag (most reliable)
                    Guid? resolvedSenderId = null;

                    if (msg.IsOutgoing || senderName.ToLower() == "you" || senderName.ToLower() == "me")
                    {
                        // Outgoing = phone owner (admin)
                        var owner = await _db.OrgMembers
                            .Where(m => m.OrgId == org.Id && m.Role == MemberRoleEnum.Admin)
                            .FirstOrDefaultAsync();
                        resolvedSenderId = owner?.Id;
                    }
                    else
                    {
                        // Try keyword match for incoming messages
                        string sName = senderName.ToLower();
                        var member = _db.OrgMembers
                            .Where(m => m.OrgId == org.Id)
                            .AsEnumerable()
                            .FirstOrDefault(m =>
                                m.Name.ToLower() == sName ||
                                sName.Contains(m.Name.ToLower()) ||
                                m.Name.ToLower().Split(' ')[0] == sName.Split(' ')[0]);
                        resolvedSenderId = member?.Id;
                    }

                    // Resolve reply_to_id from content match
                    Guid? replyToId = null;
                    if (!string.IsNullOrEmpty(msg.ReplyToContent))
                    {
                        var replyTarget = await _db.Messages
                            .Where(m => m.ChannelId == channel.Id && m.Content == msg.ReplyToContent.Trim())
                            .OrderByDescending(m => m.CreatedAt)
                            .FirstOrDefaultAsync();
                        replyToId = replyTarget?.Id;
                    }

                    var metadataJson = JsonSerializer.Serialize(new
                    {
                        sender_name = senderName,
                        is_outgoing = msg.IsOutgoing
                    });
                    var message = new Message
                    {
                        ChannelId = channel.Id,
                        OrgId = org.Id,
                        SenderId = resolvedSenderId,
                        ReplyToId = replyToId,
                        Content = messageContent,
                        CreatedAt = msgTime,
                        UpdatedAt = msgTime,
                        Metadata = JsonDocument.Parse(metadataJson)
                    };
                    _db.Messages.Add(message);
                    addedCount++;
                    _logger.LogInformation("💾 Saved: '{Msg}' | Outgoing: {Out} | SenderId: {Id} | ReplyTo: {Reply}", messageContent, msg.IsOutgoing, resolvedSenderId, replyToId);
                }
                else
                {
                    _logger.LogInformation("⏭️ Skipped duplicate message.");
                }
            }

            await _db.SaveChangesAsync();
        }
        finally
        {
            orgLock.Release();
        }

        _logger.LogInformation("🚀 [WEBHOOK COMPLETE] Successfully saved {Count} new messages.", addedCount);
        _logger.LogInformation("==============================================");

        return Ok(new { message = $"Synced {addedCount} new messages successfully." });
    }

    [HttpPost("whatsapp/media")]
    [AllowAnonymous]
    [RequestSizeLimit(10 * 1024 * 1024)]
    public async Task<IActionResult> UploadWhatsAppMedia(
        [FromForm] IFormFile file,
        [FromForm] string? orgSlug,
        [FromForm] string? deviceId,
        [FromForm] string? deviceName,
        [FromForm] string? chatName,
        [FromForm] string? senderName,
        [FromForm] string? caption,
        [FromForm] bool isOutgoing = false,
        [FromForm] long timestampMs = 0,
        [FromHeader(Name = "x-api-key")] string? apiKey = null)
    {
        _logger.LogInformation("📸 [MEDIA WEBHOOK HIT] File: '{File}' ({Len} bytes) | Chat: '{Chat}' | Outgoing: {Out}",
            file?.FileName, file?.Length ?? 0, chatName, isOutgoing);

        var (org, authError) = await ResolveAndAuthorizeOrgAsync(orgSlug, apiKey);
        if (authError != null) return authError;

        if (file == null || file.Length == 0)
            return BadRequest(new { message = "Empty file." });

        if (file.Length > 10 * 1024 * 1024)
            return BadRequest(new { message = "File too large (max 10 MB)." });

        using var stream = file.OpenReadStream();
        var magic = new byte[12];
        var readLen = await stream.ReadAsync(magic, 0, Math.Min(12, (int)file.Length));
        var mime = DetectMediaMime(magic.AsSpan(0, readLen).ToArray());
        if (!AllowedMediaMimes.Contains(mime))
            return BadRequest(new { message = $"Unsupported media type '{mime}'." });

        var normalizedChat = string.IsNullOrWhiteSpace(chatName) ? "Unknown" : chatName.Trim();
        var normalizedSender = string.IsNullOrWhiteSpace(senderName)
            ? (isOutgoing ? "You" : normalizedChat)
            : senderName.Trim();
        var fileSizeKb = Math.Max(1, (int)(file.Length / 1024));
        var safeFileName = Path.GetFileName(file.FileName);
        if (string.IsNullOrWhiteSpace(safeFileName))
            safeFileName = $"wa_image_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}.jpg";

        var orgLock = _orgSyncLocks.GetOrAdd(org.Id, _ => new SemaphoreSlim(1, 1));
        await orgLock.WaitAsync();
        try
        {
            var app = await _db.Apps.FirstOrDefaultAsync(a => a.OrgId == org.Id && (a.Name == "WhatsApp" || a.Name == "WhatsApp Interceptor"));
            if (app == null)
            {
                app = new App { OrgId = org.Id, Name = "WhatsApp", AppType = AppTypeEnum.Chat };
                _db.Apps.Add(app);
                await _db.SaveChangesAsync();
            }

            var resolvedDeviceId = await ResolveOrUpsertDeviceAsync(org.Id, deviceId, deviceName);

            var channel = await _db.Channels
                .Where(c => c.AppId == app.Id && c.DeviceId == resolvedDeviceId && c.Name != null && c.Name.ToLower() == normalizedChat.ToLower())
                .OrderBy(c => c.CreatedAt)
                .FirstOrDefaultAsync();

            if (channel == null)
            {
                channel = new Channel
                {
                    AppId = app.Id,
                    OrgId = org.Id,
                    DeviceId = resolvedDeviceId,
                    Name = normalizedChat,
                    ChannelType = ChannelTypeEnum.General
                };
                _db.Channels.Add(channel);
                await _db.SaveChangesAsync();
            }

            // Dedup: skip if same filename + size already uploaded in this channel
            var alreadyExists = await _db.MessageAttachments
                .AnyAsync(a => a.OrgId == org.Id
                    && a.FileName == safeFileName
                    && a.FileSizeKb == fileSizeKb
                    && a.Message.ChannelId == channel.Id);

            if (alreadyExists)
            {
                _logger.LogInformation("⏭️ [MEDIA DUPLICATE] '{File}' already synced for '{Chat}'", safeFileName, normalizedChat);
                return Ok(new { status = "duplicate_skipped" });
            }

            var ext = Path.GetExtension(safeFileName);
            if (string.IsNullOrWhiteSpace(ext)) ext = mime == "application/pdf" ? ".pdf" : ".jpg";
            var storageKey = $"{org.Id}/whatsapp/{channel.Id}/{Guid.NewGuid()}{ext.ToLowerInvariant()}";

            await _retention.EnsureCapacityAsync(fileSizeKb);

            stream.Position = 0;
            var (uploaded, uploadError) = await _storage.UploadAsync(storageKey, stream, mime);
            if (!uploaded)
            {
                _logger.LogWarning("WhatsApp media upload failed/full for {Chat}: {Error}", normalizedChat, uploadError);
                return StatusCode(StatusCodes.Status507InsufficientStorage, new { status = "storage_unavailable", error = uploadError });
            }

            var msgTime = timestampMs > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds(timestampMs).UtcDateTime
                : DateTime.UtcNow;

            var metadataJson = JsonSerializer.Serialize(new
            {
                sender_name = normalizedSender,
                is_outgoing = isOutgoing
            });

            var defaultContent = mime == "application/pdf" ? $"📄 {safeFileName}" : "[IMAGE]";
            var message = new Message
            {
                ChannelId = channel.Id,
                OrgId = org.Id,
                Content = string.IsNullOrWhiteSpace(caption) ? defaultContent : caption.Trim(),
                ContentType = mime == "application/pdf" ? ContentTypeEnum.File : ContentTypeEnum.Image,
                CreatedAt = msgTime,
                UpdatedAt = msgTime,
                Metadata = JsonDocument.Parse(metadataJson)
            };
            _db.Messages.Add(message);
            await _db.SaveChangesAsync();

            var attachment = new MessageAttachment
            {
                MessageId = message.Id,
                OrgId = org.Id,
                FileName = safeFileName,
                FileType = mime,
                FileSizeKb = fileSizeKb,
                StorageKey = storageKey
            };
            _db.MessageAttachments.Add(attachment);
            await _db.SaveChangesAsync();

            _logger.LogInformation("✅ [MEDIA SAVED] '{File}' ({Size} KB) -> Supabase key: {Key}", safeFileName, fileSizeKb, storageKey);
            return Ok(new { status = "uploaded", messageId = message.Id, attachmentId = attachment.Id });
        }
        finally
        {
            orgLock.Release();
        }
    }

    private async Task<(Organization? Org, IActionResult? Error)> ResolveAndAuthorizeOrgAsync(string? rawOrgSlug, string? apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            _logger.LogWarning("❌ [WEBHOOK REJECTED] Missing API Key.");
            return (null, Unauthorized(new { message = "API Key is required." }));
        }

        if (string.IsNullOrWhiteSpace(rawOrgSlug))
            return (null, BadRequest(new { message = "org_slug is required." }));

        var slug = rawOrgSlug.Trim();
        var org = await _db.Organizations.FirstOrDefaultAsync(o => o.Slug == slug);
        if (org == null)
        {
            _logger.LogWarning("❌ [WEBHOOK REJECTED] Unknown organization slug: '{OrgSlug}'", slug);
            return (null, NotFound(new { message = $"Organization '{slug}' not found." }));
        }

        var expectedKey = !string.IsNullOrWhiteSpace(org.WebhookKey)
            ? org.WebhookKey
            : _config["Webhook:ApiKey"];

        if (string.IsNullOrWhiteSpace(expectedKey))
        {
            _logger.LogError("❌ [WEBHOOK ERROR] No Webhook:ApiKey configured.");
            return (null, StatusCode(StatusCodes.Status500InternalServerError, new { message = "Webhook authentication not configured." }));
        }

        var providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(apiKey));
        var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(expectedKey));
        if (!CryptographicOperations.FixedTimeEquals(providedHash, expectedHash))
        {
            _logger.LogWarning("❌ [WEBHOOK REJECTED] Invalid API Key for org '{OrgSlug}'.", slug);
            return (null, Unauthorized(new { message = "Invalid API Key" }));
        }

        return (org, null);
    }

    private async Task<Guid?> ResolveOrUpsertDeviceAsync(Guid orgId, string? rawDeviceKey, string? rawDeviceName)
    {
        var key = rawDeviceKey?.Trim();
        if (string.IsNullOrWhiteSpace(key))
            return null;

        var name = string.IsNullOrWhiteSpace(rawDeviceName) ? key : rawDeviceName.Trim();
        var device = await _db.Devices
            .FirstOrDefaultAsync(d => d.OrgId == orgId && d.DeviceKey == key);

        if (device == null)
        {
            device = new Device
            {
                OrgId = orgId,
                DeviceKey = key,
                DeviceName = name,
                LastSeenAt = DateTime.UtcNow
            };
            _db.Devices.Add(device);
            await _db.SaveChangesAsync();
            _logger.LogInformation("📱 Registered new Device: '{Name}' ({Key}) for Org {OrgId}", name, key, orgId);
        }
        else
        {
            device.LastSeenAt = DateTime.UtcNow;
            if (!string.IsNullOrWhiteSpace(rawDeviceName) && device.DeviceName != name)
                device.DeviceName = name;
            await _db.SaveChangesAsync();
        }

        return device.Id;
    }

    private static string DetectMediaMime(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return "image/jpeg";
        if (bytes.Length >= 4 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            return "image/png";
        if (bytes.Length >= 3 && bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46)
            return "image/gif";
        if (bytes.Length >= 12 &&
            bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46 &&
            bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50)
            return "image/webp";
        if (bytes.Length >= 4 && bytes[0] == 0x25 && bytes[1] == 0x50 && bytes[2] == 0x44 && bytes[3] == 0x46)
            return "application/pdf";
        return "application/octet-stream";
    }
}
