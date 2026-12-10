namespace SRAAS.Api.DTOs;

public record MemberResponse(
    Guid Id,
    string Name,
    string Email,
    string Role,
    string Status,
    bool IsActive,
    DateTime JoinedAt
);
