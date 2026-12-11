using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SRAAS.Api.Data;
using SRAAS.Api.DTOs;
using SRAAS.Api.Helpers;
using SRAAS.Api.Services;

namespace SRAAS.Api.Controllers;

[ApiController]
[Route("api/apps")]
[Authorize]
public class AppsController : ControllerBase
{
    private readonly SraasDbContext _db;
    private readonly IChannelAccessService _channelAccess;

    public AppsController(SraasDbContext db, IChannelAccessService channelAccess)
    {
        _db = db;
        _channelAccess = channelAccess;
    }

    /// <summary>
    /// GET /api/apps — Bearer. List all apps in the current org (paginated).
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> ListApps(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken ct = default)
    {
        var orgId = GetCurrentOrgId();
        var (normalizedPage, normalizedSize, skip) = PaginationHelper.Normalize(page, pageSize);

        var query = _db.Apps
            .AsNoTracking()
            .Where(a => a.OrgId == orgId && a.IsActive);

        var totalCount = await query.CountAsync(ct);
        PaginationHelper.ApplyPageHeaders(Response, normalizedPage, normalizedSize, totalCount);

        if (totalCount == 0)
            return Ok(Array.Empty<AppResponse>());

        var apps = await query
            .OrderBy(a => a.Name)
            .ThenBy(a => a.Id)
            .Skip(skip)
            .Take(normalizedSize)
            .Select(a => new AppResponse(
                a.Id, a.Name,
                a.AppType.ToString().ToLower(),
                a.IsActive, a.CreatedAt))
            .ToListAsync(ct);

        return Ok(apps);
    }

    /// <summary>
    /// GET /api/apps/{id}/channels?deviceId={deviceId}&amp;page=1&amp;pageSize=50 — Bearer.
    /// List channels belonging to a specific app (paginated in SQL, batched last-message fetch).
    /// </summary>
    [HttpGet("{id:guid}/channels")]
    public async Task<IActionResult> ListChannels(
        Guid id,
        [FromQuery] Guid? deviceId = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken ct = default)
    {
        var (memberId, orgId, _) = GetCurrentUser();
        var isAdmin = User.IsInRole("admin");
        var (normalizedPage, normalizedSize, skip) = PaginationHelper.Normalize(page, pageSize);

        var accessibleQuery = _channelAccess
            .QueryAccessibleChannels(id, orgId, memberId, isAdmin, deviceId)
            .AsNoTracking();

        var totalCount = await accessibleQuery.CountAsync(ct);
        PaginationHelper.ApplyPageHeaders(Response, normalizedPage, normalizedSize, totalCount);

        if (totalCount == 0)
            return Ok(Array.Empty<ChannelResponse>());

        // Step 1: Order & paginate in SQL using indexed MAX(created_at) without loading Content/Metadata blobs for unpaged channels.
        var pagedChannels = await accessibleQuery
            .Select(c => new
            {
                c.Id,
                c.Name,
                ChannelType = c.ChannelType.ToString().ToLower(),
                c.IsPrivate,
                c.CreatedAt,
                LastActivityAt = _db.Messages
                    .Where(m => m.ChannelId == c.Id && !m.IsDeleted)
                    .Max(m => (DateTime?)m.CreatedAt) ?? c.CreatedAt
            })
            .OrderByDescending(c => c.LastActivityAt)
            .ThenByDescending(c => c.Id)
            .Skip(skip)
            .Take(normalizedSize)
            .ToListAsync(ct);

        if (pagedChannels.Count == 0)
            return Ok(Array.Empty<ChannelResponse>());

        // Step 2: Fetch latest message preview & metadata in one bounded batch query ONLY for the current page's channel IDs.
        var pagedIds = pagedChannels.Select(c => c.Id).ToList();
        var latestMessages = await _db.Channels
            .AsNoTracking()
            .Where(c => pagedIds.Contains(c.Id))
            .SelectMany(c => _db.Messages
                .Where(m => m.ChannelId == c.Id && !m.IsDeleted)
                .OrderByDescending(m => m.CreatedAt)
                .ThenByDescending(m => m.Id)
                .Select(m => new { m.ChannelId, m.Content, m.CreatedAt, m.Metadata })
                .Take(1))
            .ToListAsync(ct);

        var lastMsgByChannel = latestMessages.ToDictionary(m => m.ChannelId);

        var channels = pagedChannels.Select(c =>
        {
            lastMsgByChannel.TryGetValue(c.Id, out var lastMsg);

            bool isOut = false;
            if (lastMsg?.Metadata != null &&
                lastMsg.Metadata.RootElement.TryGetProperty("is_outgoing", out var outProp) &&
                outProp.ValueKind == System.Text.Json.JsonValueKind.True)
            {
                isOut = true;
            }

            return new ChannelResponse(
                c.Id,
                c.Name,
                c.ChannelType,
                c.IsPrivate,
                c.CreatedAt,
                lastMsg?.Content,
                lastMsg?.CreatedAt ?? c.CreatedAt,
                isOut);
        }).ToList();

        return Ok(channels);
    }

    private Guid GetCurrentOrgId()
    {
        return Guid.Parse(User.FindFirst("org_id")?.Value!);
    }

    private (Guid memberId, Guid orgId, string role) GetCurrentUser()
    {
        var memberId = Guid.Parse(User.FindFirst("sub")?.Value!);
        var orgId = Guid.Parse(User.FindFirst("org_id")?.Value!);
        var role = User.FindFirst("role")?.Value ?? "member";
        return (memberId, orgId, role);
    }
}
