namespace SRAAS.Api.DTOs;

public record AppResponse(
    Guid Id,
    string Name,
    string AppType,
    bool IsActive,
    DateTime CreatedAt
);
