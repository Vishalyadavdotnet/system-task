using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using SRAAS.Api.Data;
using SRAAS.Api.DTOs;
using SRAAS.Api.Entities;
using SRAAS.Api.Enums;

namespace SRAAS.Api.Services;

/// <summary>
/// Handles tenant authentication, device registration, deduplication, and persistence for incoming webhook syncs.
/// </summary>
public interface IWhatsAppSyncService
{
    Task<WebhookOperationResult> SyncMessagesAsync(SyncRequestDto request, string? apiKey, CancellationToken ct = default);
    Task<WebhookOperationResult> UploadMediaAsync(WhatsAppMediaUploadCommand command, CancellationToken ct = default);
}

public class WhatsAppSyncService : IWhatsAppSyncService
{
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> _orgSyncLocks = new();
    private static readonly Regex UnreadBannerRegex = new(@"^\d+\s+unread\s+messages?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NoiseFragmentRegex = new(
        @"^(\d+\s+unread\s+messages?|\d+\s+pages?|PDF|\d+(?:\.\d+)?\s*(?:B|KB|MB|GB)|\d+\s*(?:sec|secs|min|mins|hr|hrs)|last\s+seen\s+.+|monday|tuesday|wednesday|thursday|friday|saturday|sunday|today|yesterday|status|you|•)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CallTimerChatRegex = new(
        @"^.+\s+-\s+(?:ringing|calling|dialing|reconnecting|incoming\s+call|ongoing\s+(?:voice|video\s+)?call|\d{1,2}:\d{2}(?::\d{2})?)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SummaryCountMsgRegex = new(
        @"^\d+\s+(?:new\s+)?messages?(?:\s+from\s+\d+\s+chats?)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NotifCountFullRegex = new(
        @"\s*\(\d+\s+(?:unread\s+)?messages?\)(?:\s*:.*)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NotifCountTruncRegex = new(
        @"\s*\(\d+\s*(?:unread\s+)?(?:msgs?|m(?:e(?:s(?:s(?:a(?:g(?:es?)?)?)?)?)?)?)?\s*(?:\.\.\.|…)+\)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NotifCountTrailNumRegex = new(@"\s*\(\d+\s*$", RegexOptions.Compiled);
    private static readonly Regex LeadingSenderPrefixRegex = new(@"^(?:~\s*)?[^:\n]{1,40}:\s+", RegexOptions.Compiled);
    private static readonly Regex CollapseWhitespaceRegex = new(@"\s+", RegexOptions.Compiled);
    private static readonly HashSet<string> AllowedMediaMimes = new()
    {
        "image/jpeg", "image/png", "image/gif", "image/webp", "application/pdf"
    };

    private readonly SraasDbContext _db;
    private readonly ILogger<WhatsAppSyncService> _logger;
    private readonly ISupabaseStorageService _storage;
    private readonly IStorageRetentionService _retention;

    public WhatsAppSyncService(
        SraasDbContext db,
        ILogger<WhatsAppSyncService> logger,
        ISupabaseStorageService storage,
        IStorageRetentionService retention)
    {
        _db = db;
        _logger = logger;
        _storage = storage;
        _retention = retention;
    }

    public async Task<WebhookOperationResult> SyncMessagesAsync(
        SyncRequestDto request,
        string? apiKey,
        CancellationToken ct = default)
    {
        if (request.Messages == null || request.Messages.Count == 0)
        {
            _logger.LogDebug("Webhook sync payload contained zero messages.");
            return new WebhookOperationResult(StatusCodes.Status200OK, new { message = "No messages to sync." });
        }

        var (org, authError) = await ResolveAndAuthorizeOrgAsync(request.OrgSlug, apiKey, ct);
        if (org == null)
            return authError!;

        _logger.LogInformation("Webhook sync accepted {Count} messages for Org {OrgId}", request.Messages.Count, org.Id);

        var orgLock = _orgSyncLocks.GetOrAdd(org.Id, _ => new SemaphoreSlim(1, 1));
        await orgLock.WaitAsync(ct);
        var addedCount = 0;

        try
        {
            var appCache = new Dictionary<string, App>(StringComparer.OrdinalIgnoreCase);
            var deviceId = await ResolveOrUpsertDeviceAsync(org.Id, request.DeviceId, request.DeviceName, ct);
            var seenInBatchByChat = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            foreach (var msg in request.Messages)
            {
                var appName = ResolvePlatformAppName(msg.Platform ?? request.Platform);
                if (!appCache.TryGetValue(appName, out var app))
                {
                    app = await ResolveOrCreateAppAsync(org.Id, appName, ct);
                    appCache[appName] = app;
                }

                var rawChatName = (msg.Chat ?? "Unknown").Trim();
                var senderName = (msg.Sender ?? "Unknown").Trim();
                var messageContent = (msg.Message ?? "").Trim();

                if (string.IsNullOrEmpty(messageContent) ||
                    UnreadBannerRegex.IsMatch(messageContent) ||
                    NoiseFragmentRegex.IsMatch(messageContent) ||
                    IsLiveCallNoise(rawChatName, messageContent))
                {
                    continue;
                }

                var chatName = NormalizeChatName(rawChatName);

                var chatBatchKey = $"{appName}||{chatName}";
                if (!seenInBatchByChat.TryGetValue(chatBatchKey, out var seenMsgs))
                {
                    seenMsgs = new List<string>();
                    seenInBatchByChat[chatBatchKey] = seenMsgs;
                }
                if (seenMsgs.Any(prev => MessagesMatchForDedup(prev, messageContent)))
                    continue;
                seenMsgs.Add(messageContent);

                var channel = await ResolveOrCreateChannelAsync(org.Id, app.Id, deviceId, chatName, ct);
                var msgTime = DateTimeOffset.FromUnixTimeMilliseconds(msg.Time).UtcDateTime;

                var allChannelIds = await _db.Channels
                    .Where(c => c.AppId == app.Id && c.Name != null && c.Name.ToLower() == chatName.ToLower())
                    .Select(c => c.Id)
                    .ToListAsync(ct);

                var timeMin = msgTime.AddMinutes(-2);
                var timeMax = msgTime.AddMinutes(2);
                var recentContents = await _db.Messages
                    .Where(m => allChannelIds.Contains(m.ChannelId) && m.Content != null &&
                        ((m.CreatedAt >= timeMin && m.CreatedAt <= timeMax) ||
                         (m.CreatedAt.Hour == msgTime.Hour && m.CreatedAt.Minute == msgTime.Minute)))
                    .Select(m => m.Content!)
                    .ToListAsync(ct);

                if (recentContents.Any(existing => MessagesMatchForDedup(existing, messageContent)))
                    continue;

                var resolvedSenderId = await ResolveSenderIdAsync(org.Id, senderName, msg.IsOutgoing, ct);

                Guid? replyToId = null;
                if (!string.IsNullOrEmpty(msg.ReplyToContent))
                {
                    var trimmedReply = msg.ReplyToContent.Trim();
                    var replyTarget = await _db.Messages
                        .Where(m => m.ChannelId == channel.Id && m.Content == trimmedReply)
                        .OrderByDescending(m => m.CreatedAt)
                        .FirstOrDefaultAsync(ct);
                    replyToId = replyTarget?.Id;
                }

                var metadataJson = JsonSerializer.Serialize(new
                {
                    sender_name = senderName,
                    is_outgoing = msg.IsOutgoing
                });

                _db.Messages.Add(new Message
                {
                    ChannelId = channel.Id,
                    OrgId = org.Id,
                    SenderId = resolvedSenderId,
                    ReplyToId = replyToId,
                    Content = messageContent,
                    CreatedAt = msgTime,
                    UpdatedAt = msgTime,
                    Metadata = JsonDocument.Parse(metadataJson)
                });
                addedCount++;
            }

            await _db.SaveChangesAsync(ct);
        }
        finally
        {
            orgLock.Release();
        }

        _logger.LogInformation("Webhook sync completed for Org {OrgId}: saved {Count} new messages", org.Id, addedCount);
        return new WebhookOperationResult(StatusCodes.Status200OK, new { message = $"Synced {addedCount} new messages successfully." });
    }

    public async Task<WebhookOperationResult> UploadMediaAsync(
        WhatsAppMediaUploadCommand command,
        CancellationToken ct = default)
    {
        var file = command.File;
        _logger.LogDebug("Webhook media upload received ({Bytes} bytes, Outgoing={Out})", file?.Length ?? 0, command.IsOutgoing);

        var (org, authError) = await ResolveAndAuthorizeOrgAsync(command.OrgSlug, command.ApiKey, ct);
        if (org == null)
            return authError!;

        if (file == null || file.Length == 0)
            return new WebhookOperationResult(StatusCodes.Status400BadRequest, new { message = "Empty file." });

        if (file.Length > 10 * 1024 * 1024)
            return new WebhookOperationResult(StatusCodes.Status400BadRequest, new { message = "File too large (max 10 MB)." });

        using var stream = file.OpenReadStream();
        var magic = new byte[12];
        var readLen = await stream.ReadAsync(magic.AsMemory(0, Math.Min(12, (int)file.Length)), ct);
        var mime = DetectMediaMime(magic.AsSpan(0, readLen).ToArray());
        if (!AllowedMediaMimes.Contains(mime))
            return new WebhookOperationResult(StatusCodes.Status400BadRequest, new { message = $"Unsupported media type '{mime}'." });

        var normalizedChat = NormalizeChatName(string.IsNullOrWhiteSpace(command.ChatName) ? "Unknown" : command.ChatName.Trim());
        var normalizedSender = string.IsNullOrWhiteSpace(command.SenderName)
            ? (command.IsOutgoing ? "You" : normalizedChat)
            : command.SenderName.Trim();
        var fileSizeKb = Math.Max(1, (int)(file.Length / 1024));
        var safeFileName = Path.GetFileName(file.FileName);
        if (string.IsNullOrWhiteSpace(safeFileName))
            safeFileName = $"wa_image_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}.jpg";

        var orgLock = _orgSyncLocks.GetOrAdd(org.Id, _ => new SemaphoreSlim(1, 1));
        await orgLock.WaitAsync(ct);
        try
        {
            var app = await ResolveOrCreateAppAsync(org.Id, "WhatsApp", ct);
            var resolvedDeviceId = await ResolveOrUpsertDeviceAsync(org.Id, command.DeviceId, command.DeviceName, ct);
            var channel = await ResolveOrCreateChannelAsync(org.Id, app.Id, resolvedDeviceId, normalizedChat, ct);

            var alreadyExists = await _db.MessageAttachments
                .AnyAsync(a => a.OrgId == org.Id
                    && a.FileName == safeFileName
                    && a.FileSizeKb == fileSizeKb
                    && a.Message.ChannelId == channel.Id, ct);

            if (alreadyExists)
            {
                _logger.LogInformation("Webhook media duplicate skipped for Channel {ChannelId}", channel.Id);
                return new WebhookOperationResult(StatusCodes.Status200OK, new { status = "duplicate_skipped" });
            }

            var ext = Path.GetExtension(safeFileName);
            if (string.IsNullOrWhiteSpace(ext)) ext = mime == "application/pdf" ? ".pdf" : ".jpg";
            var storageKey = $"{org.Id}/whatsapp/{channel.Id}/{Guid.NewGuid()}{ext.ToLowerInvariant()}";

            await _retention.EnsureCapacityAsync(fileSizeKb, ct);

            stream.Position = 0;
            var (uploaded, uploadError) = await _storage.UploadAsync(storageKey, stream, mime);
            if (!uploaded)
            {
                _logger.LogWarning("Webhook media upload failed for Channel {ChannelId}: {Error}", channel.Id, uploadError);
                return new WebhookOperationResult(StatusCodes.Status507InsufficientStorage, new { status = "storage_unavailable", error = uploadError });
            }

            var msgTime = command.TimestampMs > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds(command.TimestampMs).UtcDateTime
                : DateTime.UtcNow;

            var metadataJson = JsonSerializer.Serialize(new
            {
                sender_name = normalizedSender,
                is_outgoing = command.IsOutgoing
            });

            var defaultContent = mime == "application/pdf" ? $"📄 {safeFileName}" : "[IMAGE]";
            var message = new Message
            {
                ChannelId = channel.Id,
                OrgId = org.Id,
                Content = string.IsNullOrWhiteSpace(command.Caption) ? defaultContent : command.Caption.Trim(),
                ContentType = mime == "application/pdf" ? ContentTypeEnum.File : ContentTypeEnum.Image,
                CreatedAt = msgTime,
                UpdatedAt = msgTime,
                Metadata = JsonDocument.Parse(metadataJson)
            };
            _db.Messages.Add(message);
            await _db.SaveChangesAsync(ct);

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
            await _db.SaveChangesAsync(ct);

            _logger.LogInformation("Webhook media saved ({Size} KB) for Channel {ChannelId} -> {StorageKey}", fileSizeKb, channel.Id, storageKey);
            return new WebhookOperationResult(StatusCodes.Status200OK, new { status = "uploaded", messageId = message.Id, attachmentId = attachment.Id });
        }
        finally
        {
            orgLock.Release();
        }
    }

    private async Task<(Organization? Org, WebhookOperationResult? Error)> ResolveAndAuthorizeOrgAsync(
        string? rawOrgSlug,
        string? apiKey,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            _logger.LogWarning("Webhook rejected: missing API key.");
            return (null, new WebhookOperationResult(StatusCodes.Status401Unauthorized, new { message = "API Key is required." }));
        }

        if (string.IsNullOrWhiteSpace(rawOrgSlug))
            return (null, new WebhookOperationResult(StatusCodes.Status400BadRequest, new { message = "org_slug is required." }));

        var slug = rawOrgSlug.Trim().ToLowerInvariant();
        var org = await _db.Organizations.FirstOrDefaultAsync(o => o.Slug == slug, ct);
        if (org == null)
        {
            _logger.LogWarning("Webhook rejected: unknown organization slug.");
            return (null, new WebhookOperationResult(StatusCodes.Status404NotFound, new { message = $"Organization '{slug}' not found." }));
        }

        if (string.IsNullOrWhiteSpace(org.WebhookKeyHash))
        {
            _logger.LogWarning("Webhook rejected: webhook key not configured for Org {OrgId}.", org.Id);
            return (null, new WebhookOperationResult(StatusCodes.Status401Unauthorized, new { message = "Webhook key not configured for this organization." }));
        }

        try
        {
            var providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(apiKey));
            var storedHash = Convert.FromHexString(org.WebhookKeyHash);
            if (providedHash.Length != storedHash.Length || !CryptographicOperations.FixedTimeEquals(providedHash, storedHash))
            {
                _logger.LogWarning("Webhook rejected: invalid API key for Org {OrgId}.", org.Id);
                return (null, new WebhookOperationResult(StatusCodes.Status401Unauthorized, new { message = "Invalid API Key" }));
            }
        }
        catch (FormatException)
        {
            return (null, new WebhookOperationResult(StatusCodes.Status401Unauthorized, new { message = "Invalid webhook key configuration." }));
        }

        return (org, null);
    }

    private async Task<App> ResolveOrCreateAppAsync(Guid orgId, string appName, CancellationToken ct)
    {
        App? app;
        if (appName == "WhatsApp")
        {
            app = await _db.Apps.FirstOrDefaultAsync(
                a => a.OrgId == orgId && (a.Name == "WhatsApp" || a.Name == "WhatsApp Interceptor"), ct);
            if (app != null && app.Name == "WhatsApp Interceptor")
            {
                app.Name = "WhatsApp";
                await _db.SaveChangesAsync(ct);
            }
        }
        else
        {
            var lowerApp = appName.ToLowerInvariant();
            app = await _db.Apps.FirstOrDefaultAsync(a => a.OrgId == orgId && a.Name.ToLower() == lowerApp, ct);
        }

        if (app == null)
        {
            app = new App { OrgId = orgId, Name = appName, AppType = AppTypeEnum.Chat };
            _db.Apps.Add(app);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Created App {AppId} ({AppName}) for Org {OrgId}", app.Id, appName, orgId);
        }

        return app;
    }

    private async Task<Channel> ResolveOrCreateChannelAsync(
        Guid orgId,
        Guid appId,
        Guid? deviceId,
        string chatName,
        CancellationToken ct)
    {
        var lowerChat = chatName.ToLowerInvariant();
        var channel = await _db.Channels
            .Where(c => c.AppId == appId && c.DeviceId == deviceId && c.Name != null && c.Name.ToLower() == lowerChat)
            .OrderBy(c => c.CreatedAt)
            .FirstOrDefaultAsync(ct);

        if (channel == null)
        {
            channel = new Channel
            {
                AppId = appId,
                OrgId = orgId,
                DeviceId = deviceId,
                Name = chatName,
                ChannelType = ChannelTypeEnum.General
            };
            _db.Channels.Add(channel);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Created Channel {ChannelId} for Org {OrgId} (DeviceId: {DeviceId})", channel.Id, orgId, deviceId);
        }

        return channel;
    }

    private async Task<Guid?> ResolveOrUpsertDeviceAsync(
        Guid orgId,
        string? rawDeviceKey,
        string? rawDeviceName,
        CancellationToken ct)
    {
        var key = rawDeviceKey?.Trim();
        if (string.IsNullOrWhiteSpace(key))
            return null;

        var name = string.IsNullOrWhiteSpace(rawDeviceName) ? key : rawDeviceName.Trim();
        var device = await _db.Devices.FirstOrDefaultAsync(d => d.OrgId == orgId && d.DeviceKey == key, ct);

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
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Registered new Device {DeviceId} for Org {OrgId}", device.Id, orgId);
        }
        else
        {
            device.LastSeenAt = DateTime.UtcNow;
            if (!string.IsNullOrWhiteSpace(rawDeviceName) && device.DeviceName != name)
                device.DeviceName = name;
            await _db.SaveChangesAsync(ct);
        }

        return device.Id;
    }

    private async Task<Guid?> ResolveSenderIdAsync(Guid orgId, string senderName, bool isOutgoing, CancellationToken ct)
    {
        if (isOutgoing || senderName.Equals("you", StringComparison.OrdinalIgnoreCase) || senderName.Equals("me", StringComparison.OrdinalIgnoreCase))
        {
            var owner = await _db.OrgMembers
                .Where(m => m.OrgId == orgId && m.Role == MemberRoleEnum.Admin)
                .FirstOrDefaultAsync(ct);
            return owner?.Id;
        }

        var lowerSender = senderName.ToLowerInvariant();
        var senderFirst = lowerSender.Split(' ')[0];
        var members = await _db.OrgMembers
            .Where(m => m.OrgId == orgId)
            .Select(m => new { m.Id, m.Name })
            .ToListAsync(ct);

        return members.FirstOrDefault(m =>
        {
            var lowerName = m.Name.ToLowerInvariant();
            return lowerName == lowerSender ||
                   lowerSender.Contains(lowerName) ||
                   lowerName.Split(' ')[0] == senderFirst;
        })?.Id;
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

    public static string NormalizeChatName(string rawChat)
    {
        var trimmed = rawChat.Trim();
        if (string.IsNullOrEmpty(trimmed)) return "Unknown";
        var cleaned = NotifCountFullRegex.Replace(trimmed, "").Trim();
        cleaned = NotifCountTruncRegex.Replace(cleaned, "").Trim();
        cleaned = NotifCountTrailNumRegex.Replace(cleaned, "").Trim();
        return string.IsNullOrEmpty(cleaned) ? trimmed : cleaned;
    }

    public static bool IsLiveCallNoise(string rawChat, string message)
    {
        if (!string.IsNullOrWhiteSpace(rawChat) && CallTimerChatRegex.IsMatch(rawChat.Trim()))
            return true;

        var ml = message.Trim().ToLowerInvariant();
        if (ml.StartsWith("[call:", StringComparison.Ordinal) &&
            (ml.Contains("in call") ||
             ml.Contains("tap to return") ||
             ml.Contains("ringing") ||
             ml.Contains("calling") ||
             ml.Contains("dialing") ||
             ml.Contains("connecting") ||
             ml.Contains("reconnecting") ||
             ml.Contains("ongoing")))
        {
            return true;
        }

        if (ml == "tap to return to call" ||
            ml.StartsWith("tap to return to call", StringComparison.Ordinal) ||
            ml == "ongoing voice call" ||
            ml == "ongoing video call" ||
            ml == "ringing" ||
            ml == "calling" ||
            ml == "calling..." ||
            ml == "dialing")
        {
            return true;
        }

        return SummaryCountMsgRegex.IsMatch(ml);
    }

    private static string NormalizeMsgForDedup(string rawMsg, bool stripSenderPrefix)
    {
        var s = CollapseWhitespaceRegex.Replace(rawMsg.Trim(), " ");
        if (stripSenderPrefix)
        {
            var stripped = LeadingSenderPrefixRegex.Replace(s, "", 1).Trim();
            if (!string.IsNullOrEmpty(stripped))
                s = stripped;
        }
        return s;
    }

    public static bool MessagesMatchForDedup(string a, string b)
    {
        var aExact = NormalizeMsgForDedup(a, stripSenderPrefix: false);
        var bExact = NormalizeMsgForDedup(b, stripSenderPrefix: false);
        if (string.Equals(aExact, bExact, StringComparison.OrdinalIgnoreCase))
            return true;

        var aBody = NormalizeMsgForDedup(a, stripSenderPrefix: true);
        var bBody = NormalizeMsgForDedup(b, stripSenderPrefix: true);
        if (string.Equals(aBody, bBody, StringComparison.OrdinalIgnoreCase))
            return true;

        var aTrim = aBody.TrimEnd('.', '…').Trim();
        var bTrim = bBody.TrimEnd('.', '…').Trim();
        var hasTruncation = !string.Equals(aTrim, aBody, StringComparison.Ordinal) ||
                            !string.Equals(bTrim, bBody, StringComparison.Ordinal);
        if (hasTruncation && Math.Min(aTrim.Length, bTrim.Length) >= 12)
        {
            return aTrim.StartsWith(bTrim, StringComparison.OrdinalIgnoreCase) ||
                   bTrim.StartsWith(aTrim, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    internal static string DetectMediaMime(byte[] bytes)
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
