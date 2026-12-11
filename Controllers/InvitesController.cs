using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SRAAS.Api.Data;
using SRAAS.Api.DTOs;
using SRAAS.Api.Entities;
using SRAAS.Api.Enums;
using SRAAS.Api.Helpers;
using SRAAS.Api.Services;
using System.Security.Cryptography;
using System.Text.Json;

namespace SRAAS.Api.Controllers;

[ApiController]
[Route("api/invites")]
public class InvitesController : ControllerBase
{
    private readonly SraasDbContext _db;
    private readonly IPasswordService _passwordService;
    private readonly IAuditService _audit;

    public InvitesController(SraasDbContext db, IPasswordService passwordService, IAuditService audit)
    {
        _db = db;
        _passwordService = passwordService;
        _audit = audit;
    }

    /// <summary>
    /// POST /api/invites/create — Admin only. Generate a new invite code.
    /// </summary>
    [HttpPost("create")]
    [Authorize(Policy = "AdminOnly")]
    public async Task<IActionResult> CreateInvite([FromBody] CreateInviteRequest request)
    {
        var (memberId, orgId, _) = GetCurrentUser();

        var org = await _db.Organizations.FindAsync(orgId);
        if (org == null) return NotFound();

        var code = GenerateInviteCode();
        var inviteType = request.InviteType?.ToLower() == "single"
            ? InviteTypeEnum.Single
            : InviteTypeEnum.Multi;

        var invite = new OrgInvite
        {
            OrgId = orgId,
            CreatedBy = memberId,
            InviteCode = code,
            InviteType = inviteType,
            MaxUses = inviteType == InviteTypeEnum.Single ? 1 : request.MaxUses,
            ExpiresAt = DateTime.UtcNow.AddDays(request.ExpiryDays)
        };

        _db.OrgInvites.Add(invite);
        await _db.SaveChangesAsync();

        await _audit.LogAsync(orgId, memberId, "invite.created",
            targetType: "invite", targetId: invite.Id,
            metadata: new { inviteCode = code, maxUses = invite.MaxUses });

        var inviteUrl = $"https://app.sraas.com/join/{org.Slug}/{code}";

        return Ok(new InviteResponse(
            invite.Id, code, invite.InviteType.ToString().ToLower(),
            invite.MaxUses, invite.UsedCount, invite.ExpiresAt,
            invite.IsActive, inviteUrl, invite.CreatedAt));
    }

    /// <summary>
    /// GET /api/invites — Admin only. List all invites for the org (paginated).
    /// </summary>
    [HttpGet]
    [Authorize(Policy = "AdminOnly")]
    public async Task<IActionResult> ListInvites(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken ct = default)
    {
        var (_, orgId, _) = GetCurrentUser();
        var (normalizedPage, normalizedSize, skip) = PaginationHelper.Normalize(page, pageSize);

        var org = await _db.Organizations.AsNoTracking().FirstOrDefaultAsync(o => o.Id == orgId, ct);
        if (org == null) return NotFound();

        var query = _db.OrgInvites
            .AsNoTracking()
            .Where(i => i.OrgId == orgId);

        var totalCount = await query.CountAsync(ct);
        PaginationHelper.ApplyPageHeaders(Response, normalizedPage, normalizedSize, totalCount);

        if (totalCount == 0)
            return Ok(Array.Empty<InviteResponse>());

        var invites = await query
            .OrderByDescending(i => i.CreatedAt)
            .ThenByDescending(i => i.Id)
            .Skip(skip)
            .Take(normalizedSize)
            .Select(i => new InviteResponse(
                i.Id, i.InviteCode, i.InviteType.ToString().ToLower(),
                i.MaxUses, i.UsedCount, i.ExpiresAt,
                i.IsActive,
                $"https://app.sraas.com/join/{org.Slug}/{i.InviteCode}",
                i.CreatedAt))
            .ToListAsync(ct);

        return Ok(invites);
    }

    /// <summary>
    /// DELETE /api/invites/{id} — Admin only. Deactivate an invite.
    /// </summary>
    [HttpDelete("{id:guid}")]
    [Authorize(Policy = "AdminOnly")]
    public async Task<IActionResult> DeactivateInvite(Guid id)
    {
        var (memberId, orgId, _) = GetCurrentUser();

        var invite = await _db.OrgInvites
            .FirstOrDefaultAsync(i => i.Id == id && i.OrgId == orgId);

        if (invite == null) return NotFound();

        invite.IsActive = false;
        await _db.SaveChangesAsync();

        await _audit.LogAsync(orgId, memberId, "invite.deactivated",
            targetType: "invite", targetId: invite.Id);

        return Ok(new { message = "Invite deactivated." });
    }

    /// <summary>
    /// POST /api/invites/join — Public. Join an org via invite code.
    /// Transaction-safe with race condition prevention.
    /// </summary>
    [HttpPost("join")]
    public async Task<IActionResult> JoinOrg([FromBody] JoinRequest request)
    {
        var (pwdOk, pwdErr) = PasswordPolicyValidator.Validate(request.Password);
        if (!pwdOk)
            return BadRequest(new { message = pwdErr });

        var normalizedEmail = request.Email.Trim().ToLowerInvariant();
        var normalizedSlug = request.OrgSlug.Trim().ToLowerInvariant();
        var normalizedCode = request.InviteCode.Trim();
        var passwordHash = _passwordService.Hash(request.Password);

        return await SerializableRetryHelper.ExecuteAsync<IActionResult>(_db, async () =>
        {
            var invite = await _db.OrgInvites
                .Include(i => i.Organization)
                .FirstOrDefaultAsync(i =>
                    i.InviteCode == normalizedCode &&
                    i.Organization.Slug == normalizedSlug &&
                    i.IsActive &&
                    i.ExpiresAt > DateTime.UtcNow);

            if (invite == null)
                return BadRequest(new { message = "Invalid or expired invite link." });

            if (invite.UsedCount >= invite.MaxUses)
                return BadRequest(new { message = "This invite link has reached its limit." });

            var actualCount = await _db.OrgMembers
                .CountAsync(m => m.OrgId == invite.OrgId && m.IsActive);

            if (actualCount >= invite.Organization.SeatLimit)
                return BadRequest(new { message = "Organisation is full. Contact your admin." });

            var exists = await _db.OrgMembers
                .AnyAsync(m => m.OrgId == invite.OrgId && m.Email.ToLower() == normalizedEmail);

            if (exists)
                return BadRequest(new { message = "An account with this email already exists in this organisation." });

            var member = new OrgMember
            {
                OrgId = invite.OrgId,
                InviteId = invite.Id,
                Name = request.Name.Trim(),
                Email = normalizedEmail,
                PasswordHash = passwordHash,
                Role = MemberRoleEnum.Member
            };

            _db.OrgMembers.Add(member);
            invite.UsedCount++;
            invite.Organization.SeatsUsed++;

            await _db.SaveChangesAsync();

            _db.AuditLogs.Add(new AuditLog
            {
                OrgId = invite.OrgId,
                ActorId = member.Id,
                Action = "member.joined",
                TargetType = "member",
                TargetId = member.Id,
                Metadata = JsonDocument.Parse(
                    JsonSerializer.Serialize(new { inviteCode = invite.InviteCode }))
            });

            await _db.SaveChangesAsync();
            return Ok(new { message = "Joined successfully.", memberId = member.Id });
        });
    }

    private static string GenerateInviteCode()
    {
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // No O, 0, I, 1
        var bytes = RandomNumberGenerator.GetBytes(8);
        return new string(bytes.Select(b => chars[b % chars.Length]).ToArray());
    }

    private (Guid memberId, Guid orgId, string role) GetCurrentUser()
    {
        var memberId = Guid.Parse(User.FindFirst("sub")?.Value!);
        var orgId = Guid.Parse(User.FindFirst("org_id")?.Value!);
        var role = User.FindFirst("role")?.Value ?? "member";
        return (memberId, orgId, role);
    }
}
