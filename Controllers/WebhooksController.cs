using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SRAAS.Api.Data;
using SRAAS.Api.Entities;
using SRAAS.Api.Enums;
using System.Collections.Concurrent;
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

    public WebhooksController(SraasDbContext db, ILogger<WebhooksController> logger, IConfiguration config)
    {
        _db = db;
        _logger = logger;
        _config = config;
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

        var expectedKey = _config["Webhook:ApiKey"] ?? "SRAAS_SECRET_WEBHOOK_KEY_123";
        if (string.IsNullOrEmpty(apiKey) || apiKey != expectedKey)
        {
            _logger.LogWarning("❌ [WEBHOOK REJECTED] Invalid API Key provided.");
            return Unauthorized(new { message = "Invalid API Key" });
        }

        if (request.Messages == null || !request.Messages.Any())
        {
            _logger.LogInformation("⚠️ [WEBHOOK INFO] Payload received, but no messages to sync.");
            return Ok(new { message = "No messages to sync." });
        }

        _logger.LogInformation("✅ [WEBHOOK ACCEPTED] Received {Count} messages. OrgSlug: {OrgSlug}", request.Messages.Count, request.OrgSlug);

        // Identify Organization
        var orgSlug = request.OrgSlug ?? "new-startup";
        var org = await _db.Organizations.FirstOrDefaultAsync(o => o.Slug == orgSlug);
        
        if (org == null)
        {
            org = await _db.Organizations.FirstOrDefaultAsync();
        }
        if (org == null)
        {
            _logger.LogError("❌ [WEBHOOK ERROR] No organization found in database!");
            return BadRequest(new { message = "No organization found in database." });
        }

        // Find or create the App + process messages under per-org lock to prevent race-condition duplicates
        var orgLock = _orgSyncLocks.GetOrAdd(org.Id, _ => new SemaphoreSlim(1, 1));
        await orgLock.WaitAsync();
        int addedCount = 0;

        try
        {
            var appCache = new Dictionary<string, App>(StringComparer.OrdinalIgnoreCase);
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

                // Find channel — pick the OLDEST one if duplicates exist (fixes race condition)
                var channel = await _db.Channels
                    .Where(c => c.AppId == app.Id && c.Name != null && c.Name.ToLower() == chatName.ToLower())
                    .OrderBy(c => c.CreatedAt)
                    .FirstOrDefaultAsync();

                if (channel == null)
                {
                    channel = new Channel
                    {
                        AppId = app.Id,
                        OrgId = org.Id,
                        Name = chatName,
                        ChannelType = ChannelTypeEnum.General
                    };
                    _db.Channels.Add(channel);
                    await _db.SaveChangesAsync();
                    _logger.LogInformation("🆕 Created new Channel: '{Chat}'", chatName);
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
}
