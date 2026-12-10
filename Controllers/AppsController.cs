using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SRAAS.Api.Data;
using SRAAS.Api.DTOs;

namespace SRAAS.Api.Controllers;

[ApiController]
[Route("api/apps")]
[Authorize]
public class AppsController : ControllerBase
{
    private readonly SraasDbContext _db;

    public AppsController(SraasDbContext db)
    {
        _db = db;
    }

    /// <summary>
    /// GET /api/apps — Bearer. List all apps in the current org.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> ListApps()
    {
        var orgId = GetCurrentOrgId();

        var apps = await _db.Apps
            .Where(a => a.OrgId == orgId && a.IsActive)
            .OrderBy(a => a.Name)
            .Select(a => new AppResponse(
                a.Id, a.Name,
                a.AppType.ToString().ToLower(),
                a.IsActive, a.CreatedAt))
            .ToListAsync();

        return Ok(apps);
    }

    /// <summary>
    /// GET /api/apps/{id}/channels?deviceId={deviceId} — Bearer. List channels belonging to a specific app (optionally scoped to a device).
    /// </summary>
    [HttpGet("{id:guid}/channels")]
    public async Task<IActionResult> ListChannels(Guid id, [FromQuery] Guid? deviceId = null)
    {
        var (memberId, orgId, role) = GetCurrentUser();
        var isAdmin = string.Equals(role, "admin", StringComparison.OrdinalIgnoreCase);

        var rawChannels = await _db.Channels
            .Where(c => c.AppId == id
                && c.OrgId == orgId
                && (!deviceId.HasValue || c.DeviceId == deviceId.Value)
                && (isAdmin || !c.IsPrivate || _db.ChannelMembers.Any(cm => cm.ChannelId == c.Id && cm.OrgMemberId == memberId)))
            .Select(c => new
            {
                c.Id,
                c.Name,
                ChannelType = c.ChannelType.ToString().ToLower(),
                c.IsPrivate,
                c.CreatedAt,
                LastMsg = _db.Messages
                    .Where(m => m.ChannelId == c.Id && !m.IsDeleted)
                    .OrderByDescending(m => m.CreatedAt)
                    .Select(m => new { m.Content, m.CreatedAt, m.Metadata })
                    .FirstOrDefault()
            })
            .ToListAsync();

        var channels = rawChannels
            .OrderByDescending(c => c.LastMsg?.CreatedAt ?? c.CreatedAt)
            .Select(c =>
            {
                bool isOut = false;
                if (c.LastMsg?.Metadata != null &&
                    c.LastMsg.Metadata.RootElement.TryGetProperty("is_outgoing", out var outProp) &&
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
                    c.LastMsg?.Content,
                    c.LastMsg?.CreatedAt ?? c.CreatedAt,
                    isOut);
            })
            .ToList();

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
