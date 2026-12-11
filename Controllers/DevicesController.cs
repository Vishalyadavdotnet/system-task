using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SRAAS.Api.Data;
using SRAAS.Api.Helpers;

namespace SRAAS.Api.Controllers;

public record DeviceSummaryDto(
    Guid Id,
    string DeviceKey,
    string DeviceName,
    DateTime LastSeenAt,
    DateTime CreatedAt,
    int ChannelCount,
    int MessageCount);

public record RenameDeviceRequest(string DeviceName);

[ApiController]
[Route("api/devices")]
[Authorize]
public class DevicesController : ControllerBase
{
    private readonly SraasDbContext _db;

    public DevicesController(SraasDbContext db)
    {
        _db = db;
    }

    [HttpGet]
    public async Task<IActionResult> ListDevices(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken ct = default)
    {
        var orgId = Guid.Parse(User.FindFirst("org_id")?.Value!);
        var (normalizedPage, normalizedSize, skip) = PaginationHelper.Normalize(page, pageSize);

        var query = _db.Devices
            .AsNoTracking()
            .Where(d => d.OrgId == orgId);

        var totalCount = await query.CountAsync(ct);
        PaginationHelper.ApplyPageHeaders(Response, normalizedPage, normalizedSize, totalCount);

        if (totalCount == 0)
            return Ok(Array.Empty<DeviceSummaryDto>());

        var pagedDevices = await query
            .OrderByDescending(d => d.LastSeenAt)
            .ThenByDescending(d => d.Id)
            .Skip(skip)
            .Take(normalizedSize)
            .Select(d => new { d.Id, d.DeviceKey, d.DeviceName, d.LastSeenAt, d.CreatedAt })
            .ToListAsync(ct);

        if (pagedDevices.Count == 0)
            return Ok(Array.Empty<DeviceSummaryDto>());

        var deviceIds = pagedDevices.Select(d => d.Id).ToList();

        var channelCountRows = await _db.Channels
            .AsNoTracking()
            .Where(c => c.OrgId == orgId && c.DeviceId != null && deviceIds.Contains(c.DeviceId.Value))
            .GroupBy(c => c.DeviceId!.Value)
            .Select(g => new { DeviceId = g.Key, Count = g.Count() })
            .ToListAsync(ct);

        var messageCountRows = await _db.Messages
            .AsNoTracking()
            .Where(m => m.OrgId == orgId && !m.IsDeleted && m.Channel.DeviceId != null && deviceIds.Contains(m.Channel.DeviceId.Value))
            .GroupBy(m => m.Channel.DeviceId!.Value)
            .Select(g => new { DeviceId = g.Key, Count = g.Count() })
            .ToListAsync(ct);

        var channelCounts = channelCountRows.ToDictionary(x => x.DeviceId, x => x.Count);
        var messageCounts = messageCountRows.ToDictionary(x => x.DeviceId, x => x.Count);

        var devices = pagedDevices.Select(d => new DeviceSummaryDto(
            d.Id,
            d.DeviceKey,
            d.DeviceName,
            d.LastSeenAt,
            d.CreatedAt,
            channelCounts.GetValueOrDefault(d.Id),
            messageCounts.GetValueOrDefault(d.Id))).ToList();

        return Ok(devices);
    }

    [HttpPatch("{id:guid}")]
    public async Task<IActionResult> RenameDevice(Guid id, [FromBody] RenameDeviceRequest req, CancellationToken ct)
    {
        var orgId = Guid.Parse(User.FindFirst("org_id")?.Value!);
        var device = await _db.Devices.FirstOrDefaultAsync(d => d.Id == id && d.OrgId == orgId, ct);
        if (device == null) return NotFound();

        if (!string.IsNullOrWhiteSpace(req.DeviceName))
        {
            device.DeviceName = req.DeviceName.Trim();
            await _db.SaveChangesAsync(ct);
        }

        return Ok(new { device.Id, device.DeviceName });
    }
}
