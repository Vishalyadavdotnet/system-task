using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SRAAS.Api.Data;
using SRAAS.Api.DTOs;
using SRAAS.Api.Entities;
using SRAAS.Api.Enums;
using SRAAS.Api.Helpers;
using SRAAS.Api.Services;

namespace SRAAS.Api.Controllers;

[ApiController]
[Route("api/channels")]
[Authorize]
public class ChannelsController : ControllerBase
{
    private readonly SraasDbContext _db;
    private readonly IAuditService _audit;
    private readonly IChannelAccessService _channelAccess;

    public ChannelsController(SraasDbContext db, IAuditService audit, IChannelAccessService channelAccess)
    {
        _db = db;
        _audit = audit;
        _channelAccess = channelAccess;
    }

    [HttpPost]
    public async Task<IActionResult> CreateChannel([FromBody] CreateChannelRequest request)
    {
        var (memberId, orgId, _) = GetCurrentUser();

        var app = await _db.Apps.FirstOrDefaultAsync(a => a.Id == request.AppId && a.OrgId == orgId);
        if (app == null)
            return BadRequest(new { message = "App not found in your organisation." });

        var channelType = Enum.TryParse<ChannelTypeEnum>(request.ChannelType, true, out var ct)
            ? ct : ChannelTypeEnum.General;

        var channel = new Channel
        {
            AppId = request.AppId, OrgId = orgId, Name = request.Name,
            ChannelType = channelType, IsPrivate = request.IsPrivate, CreatedBy = memberId
        };

        _db.Channels.Add(channel);
        _db.ChannelMembers.Add(new ChannelMember { Channel = channel, OrgMemberId = memberId });
        await _db.SaveChangesAsync();

        await _audit.LogAsync(orgId, memberId, "channel.created", "channel", channel.Id);

        return Ok(new ChannelResponse(channel.Id, channel.Name,
            channel.ChannelType.ToString().ToLower(), channel.IsPrivate, channel.CreatedAt));
    }

    [HttpGet("{channelId:guid}/messages")]
    public async Task<IActionResult> GetMessages(
        Guid channelId,
        [FromQuery] Guid? before = null,
        [FromQuery] int limit = 50,
        CancellationToken ct = default)
    {
        var (memberId, orgId, _) = GetCurrentUser();
        limit = Math.Clamp(limit, 1, 100);

        var (access, _) = await _channelAccess.GetAuthorizedChannelAsync(
            channelId, orgId, memberId, User.IsInRole("admin"), ct);
        if (access == ChannelAccessResult.NotFound)
            return NotFound(new { message = "Channel not found." });
        if (access == ChannelAccessResult.Forbidden)
            return Forbid();

        var query = _db.Messages
            .AsNoTracking()
            .Where(m => m.ChannelId == channelId && m.OrgId == orgId && !m.IsDeleted);

        if (before.HasValue)
        {
            var cursor = await _db.Messages
                .AsNoTracking()
                .Where(m => m.Id == before.Value && m.ChannelId == channelId && m.OrgId == orgId && !m.IsDeleted)
                .Select(m => new { m.Id, m.CreatedAt })
                .FirstOrDefaultAsync(ct);
            if (cursor == null)
                return BadRequest(new { message = "Invalid pagination cursor for this channel." });

            // Deterministic tie-breaker when multiple synced messages share CreatedAt
            query = query.Where(m =>
                m.CreatedAt < cursor.CreatedAt ||
                (m.CreatedAt == cursor.CreatedAt && m.Id.CompareTo(cursor.Id) < 0));
        }

        var fetched = await query
            .OrderByDescending(m => m.CreatedAt)
            .ThenByDescending(m => m.Id)
            .Take(limit + 1)
            .AsSplitQuery()
            .Include(m => m.Sender)
            .Include(m => m.Attachments)
            .Include(m => m.Reactions).ThenInclude(r => r.OrgMember)
            .ToListAsync(ct);

        var hasMore = fetched.Count > limit;
        var messages = hasMore ? fetched.Take(limit).ToList() : fetched;
        Guid? nextCursor = hasMore && messages.Count > 0 ? messages[^1].Id : null;
        PaginationHelper.ApplyCursorHeaders(Response, limit, hasMore, nextCursor);

        var result = messages.AsEnumerable().Reverse().Select(m => {
            string? senderName = m.Sender?.Name;
            if (string.IsNullOrEmpty(senderName) && m.Metadata != null)
            {
                if (m.Metadata.RootElement.TryGetProperty("sender_name", out var prop))
                {
                    senderName = prop.GetString();
                }
            }

            // Extract metadata as a dictionary for the frontend
            Dictionary<string, object?>? meta = null;
            if (m.Metadata != null)
            {
                meta = new Dictionary<string, object?>();
                foreach (var p in m.Metadata.RootElement.EnumerateObject())
                {
                    meta[p.Name] = p.Value.ValueKind switch
                    {
                        System.Text.Json.JsonValueKind.True => true,
                        System.Text.Json.JsonValueKind.False => false,
                        System.Text.Json.JsonValueKind.String => p.Value.GetString(),
                        System.Text.Json.JsonValueKind.Number => p.Value.GetDouble(),
                        _ => p.Value.ToString()
                    };
                }
            }

            return new MessageResponse(
                m.Id, m.ChannelId, m.SenderId, senderName, m.ReplyToId, m.Content,
                m.ContentType.ToString().ToLower(), m.IsEdited, m.IsDeleted, m.CreatedAt, m.UpdatedAt,
                m.Attachments.Select(a => new AttachmentResponse(a.Id, a.FileName, a.FileType, a.FileSizeKb)).ToList(),
                m.Reactions.Select(r => new ReactionResponse(r.Id, r.Emoji, r.OrgMemberId, r.OrgMember?.Name)).ToList(),
                meta);
        });

        return Ok(result);
    }

    private Guid GetCurrentOrgId() => Guid.Parse(User.FindFirst("org_id")?.Value!);

    private (Guid memberId, Guid orgId, string role) GetCurrentUser()
    {
        var memberId = Guid.Parse(User.FindFirst("sub")?.Value!);
        var orgId = Guid.Parse(User.FindFirst("org_id")?.Value!);
        var role = User.FindFirst("role")?.Value ?? "member";
        return (memberId, orgId, role);
    }
}
