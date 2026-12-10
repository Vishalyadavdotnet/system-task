using System.ComponentModel.DataAnnotations;

namespace SRAAS.Api.DTOs;

public record CreateInviteRequest(
    [Range(1, 500)] int MaxUses = 1,
    [Range(1, 365)] int ExpiryDays = 7,
    [MaxLength(20)] string InviteType = "multi"
);

public record JoinRequest(
    [Required, MaxLength(64)] string InviteCode,
    [Required, MaxLength(100)] string OrgSlug,
    [Required, MinLength(2), MaxLength(100)] string Name,
    [Required, EmailAddress, MaxLength(255)] string Email,
    [Required, MinLength(12), MaxLength(128)] string Password
);

public record InviteResponse(
    Guid Id,
    string InviteCode,
    string InviteType,
    int MaxUses,
    int UsedCount,
    DateTime ExpiresAt,
    bool IsActive,
    string InviteUrl,
    DateTime CreatedAt
);
