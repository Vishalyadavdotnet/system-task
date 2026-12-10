using System.ComponentModel.DataAnnotations;

namespace SRAAS.Api.DTOs;

public record CreateChannelRequest(
    [Required] Guid AppId,
    [Required, MinLength(1), MaxLength(120)] string Name,
    [MaxLength(30)] string ChannelType = "general",
    bool IsPrivate = false
);

public record ChannelResponse(
    Guid Id,
    string? Name,
    string ChannelType,
    bool IsPrivate,
    DateTime CreatedAt,
    string? LastMessage = null,
    DateTime? LastMessageAt = null,
    bool LastMessageIsOutgoing = false
);
