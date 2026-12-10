namespace SRAAS.Api.DTOs;

public record AuditLogResponse(
    Guid Id,
    Guid? ActorId,
    string? ActorName,
    string Action,
    string? TargetType,
    Guid? TargetId,
    DateTime CreatedAt
);
