using System.ComponentModel.DataAnnotations;

namespace SRAAS.Api.DTOs;

public record LoginRequest(
    [Required, EmailAddress, MaxLength(255)] string Email,
    [Required, MinLength(1), MaxLength(128)] string Password,
    [Required, MaxLength(100)] string OrgSlug
);

public record RefreshRequest(
    [Required, MinLength(10), MaxLength(512)] string RefreshToken
);

public record AuthMemberDto(Guid Id, string Email, string Name, string Role);

public record AuthResponse(string AccessToken, string RefreshToken, AuthMemberDto? Member = null);
