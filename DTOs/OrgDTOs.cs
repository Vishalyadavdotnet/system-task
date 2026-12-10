using System.ComponentModel.DataAnnotations;

namespace SRAAS.Api.DTOs;

public record OrgResponse(
    Guid Id,
    string Name,
    string Slug,
    int SeatLimit,
    int SeatsUsed,
    DateTime CreatedAt
);

public record UpdateSeatLimitRequest(
    [Range(1, 500)] int NewSeatLimit
);

public record RegisterOrgRequest(
    [Required, MinLength(2), MaxLength(120)] string OrgName,
    [Required, MinLength(2), MaxLength(100), RegularExpression("^[a-z0-9-]+$", ErrorMessage = "Slug must be lowercase alphanumeric with hyphens.")] string OrgSlug,
    [Required, MinLength(2), MaxLength(100)] string AdminName,
    [Required, EmailAddress, MaxLength(255)] string AdminEmail,
    [Required, MinLength(12), MaxLength(128)] string AdminPassword
);
