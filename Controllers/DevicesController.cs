using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SRAAS.Api.Data;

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
    public async Task<IActionResult> ListDevices(CancellationToken ct)
    {
        var orgId = Guid.Parse(User.FindFirst("org_id")?.Value!);

        var devices = await _db.Devices
            .Where(d => d.OrgId == orgId)
            .OrderByDescending(d => d.LastSeenAt)
            .Select(d => new DeviceSummaryDto(
                d.Id,
                d.DeviceKey,
                d.DeviceName,
                d.LastSeenAt,
                d.CreatedAt,
                d.Channels.Count,
                d.Channels.SelectMany(c => c.Messages).Count(m => !m.IsDeleted)))
            .ToListAsync(ct);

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
