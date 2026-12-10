using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using SRAAS.Api.Data;
using SRAAS.Api.DTOs;
using SRAAS.Api.Entities;
using SRAAS.Api.Enums;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;

namespace SRAAS.Api.Services;

public interface IAuthService
{
    Task<AuthResponse?> LoginAsync(LoginRequest request);
    Task<AuthResponse?> RefreshAsync(string rawRefreshToken);
    Task LogoutAsync(Guid memberId);
    string GenerateJwt(OrgMember member);
}

public class AuthService : IAuthService
{
    private static readonly Lazy<string> _dummyHash =
        new(() => Isopoh.Cryptography.Argon2.Argon2.Hash("sraas_constant_timing_dummy_pad"));

    private readonly SraasDbContext _db;
    private readonly IPasswordService _passwordService;
    private readonly IAuditService _audit;
    private readonly IConfiguration _config;

    public AuthService(
        SraasDbContext db,
        IPasswordService passwordService,
        IAuditService audit,
        IConfiguration config)
    {
        _db = db;
        _passwordService = passwordService;
        _audit = audit;
        _config = config;
    }

    public async Task<AuthResponse?> LoginAsync(LoginRequest request)
    {
        var normalizedEmail = request.Email.Trim().ToLowerInvariant();
        var normalizedSlug = request.OrgSlug.Trim().ToLowerInvariant();

        var member = await _db.OrgMembers
            .Include(m => m.Organization)
            .FirstOrDefaultAsync(m =>
                m.Email.ToLower() == normalizedEmail &&
                m.Organization.Slug == normalizedSlug &&
                m.IsActive);

        // Always execute Argon2 verify so response timing doesn't reveal whether account exists/is locked
        var hashToVerify = member?.PasswordHash ?? _dummyHash.Value;
        var passwordValid = _passwordService.Verify(request.Password, hashToVerify);

        if (member == null)
        {
            var org = await _db.Organizations.FirstOrDefaultAsync(o => o.Slug == normalizedSlug);
            if (org != null)
            {
                await _audit.LogAsync(org.Id, null, "auth.login_failed");
            }
            return null;
        }

        if (member.LockedUntil.HasValue && member.LockedUntil.Value > DateTime.UtcNow)
        {
            await _audit.LogAsync(member.OrgId, member.Id, "auth.login_locked",
                targetType: "member", targetId: member.Id);
            return null;
        }

        if (!passwordValid)
        {
            member.FailedLoginAttempts++;
            if (member.FailedLoginAttempts >= 5)
            {
                member.LockedUntil = DateTime.UtcNow.AddMinutes(15);
                member.FailedLoginAttempts = 0;
            }
            await _db.SaveChangesAsync();
            await _audit.LogAsync(member.OrgId, member.Id, "auth.login_failed",
                targetType: "member", targetId: member.Id);
            return null;
        }

        member.FailedLoginAttempts = 0;
        member.LockedUntil = null;

        var accessToken = GenerateJwt(member);
        var rawRefreshToken = GenerateSecureToken();

        _db.RefreshTokens.Add(new RefreshToken
        {
            MemberId = member.Id,
            OrgId = member.OrgId,
            TokenHash = ComputeSha256(rawRefreshToken),
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        });

        await _db.SaveChangesAsync();

        await _audit.LogAsync(member.OrgId, member.Id, "auth.login",
            targetType: "member", targetId: member.Id);

        return new AuthResponse(accessToken, rawRefreshToken, ToMemberDto(member));
    }

    public async Task<AuthResponse?> RefreshAsync(string rawRefreshToken)
    {
        var tokenHash = ComputeSha256(rawRefreshToken);

        Guid? reuseMemberId = null;
        Guid? reuseOrgId = null;

        var result = await SerializableRetryHelper.ExecuteAsync<AuthResponse?>(_db, async () =>
        {
            reuseMemberId = null;
            reuseOrgId = null;

            var stored = await _db.RefreshTokens
                .Include(t => t.Member)
                .FirstOrDefaultAsync(t => t.TokenHash == tokenHash);

            if (stored == null)
                return null;

            // Reuse detection: if an already-revoked token is replayed, revoke the entire token family
            if (stored.IsRevoked)
            {
                await _db.RefreshTokens
                    .Where(t => t.MemberId == stored.MemberId && !t.IsRevoked)
                    .ExecuteUpdateAsync(s => s.SetProperty(t => t.IsRevoked, true));
                reuseMemberId = stored.MemberId;
                reuseOrgId = stored.OrgId;
                return null;
            }

            if (stored.ExpiresAt <= DateTime.UtcNow || !stored.Member.IsActive)
                return null;

            // Rotate: mark old token revoked (retain for reuse detection) and issue a new one
            stored.IsRevoked = true;
            stored.LastUsedAt = DateTime.UtcNow;

            var newRawToken = GenerateSecureToken();
            _db.RefreshTokens.Add(new RefreshToken
            {
                MemberId = stored.MemberId,
                OrgId = stored.OrgId,
                TokenHash = ComputeSha256(newRawToken),
                ExpiresAt = DateTime.UtcNow.AddDays(30)
            });

            await _db.SaveChangesAsync();
            var newAccessToken = GenerateJwt(stored.Member);
            return new AuthResponse(newAccessToken, newRawToken, ToMemberDto(stored.Member));
        });

        if (reuseMemberId.HasValue && reuseOrgId.HasValue)
        {
            await _audit.LogAsync(reuseOrgId.Value, reuseMemberId.Value, "auth.refresh_reuse_detected",
                targetType: "member", targetId: reuseMemberId.Value);
        }

        return result;
    }

    public async Task LogoutAsync(Guid memberId)
    {
        await _db.RefreshTokens
            .Where(t => t.MemberId == memberId && !t.IsRevoked)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.IsRevoked, true));

        var member = await _db.OrgMembers.FindAsync(memberId);
        if (member != null)
        {
            await _audit.LogAsync(member.OrgId, member.Id, "auth.logout",
                targetType: "member", targetId: member.Id);
        }
    }

    public string GenerateJwt(OrgMember member)
    {
        var key = new SymmetricSecurityKey(
            Encoding.UTF8.GetBytes(_config["Jwt:Secret"]!));

        var claims = new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, member.Id.ToString()),
            new Claim("org_id", member.OrgId.ToString()),
            new Claim("role", member.Role.ToString().ToLower()),
            new Claim(JwtRegisteredClaimNames.Email, member.Email),
            new Claim(JwtRegisteredClaimNames.Name, member.Name),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString())
        };

        var token = new JwtSecurityToken(
            issuer: _config["Jwt:Issuer"],
            audience: _config["Jwt:Audience"],
            claims: claims,
            expires: DateTime.UtcNow.AddMinutes(15),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static AuthMemberDto ToMemberDto(OrgMember member) =>
        new(member.Id, member.Email, member.Name, member.Role.ToString().ToLower());

    private static string ComputeSha256(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes).ToLower();
    }

    private static string GenerateSecureToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(64);
        return Convert.ToBase64String(bytes);
    }
}
