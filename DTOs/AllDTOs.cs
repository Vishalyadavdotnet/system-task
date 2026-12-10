using System.ComponentModel.DataAnnotations;

namespace SRAAS.Api.DTOs;

// ═══════════════════════════════════════════════════
//  AUTH DTOs
// ═══════════════════════════════════════════════════

public record LoginRequest(
    [property: Required, EmailAddress, MaxLength(255)] string Email,
    [property: Required, MinLength(6), MaxLength(128)] string Password,
    [property: Required, MaxLength(100)] string OrgSlug
);

public record RefreshRequest(
    [property: Required, MinLength(10), MaxLength(512)] string RefreshToken
);

public record AuthMemberDto(Guid Id, string Email, string Name, string Role);

public record AuthResponse(string AccessToken, string RefreshToken, AuthMemberDto? Member = null);

// ═══════════════════════════════════════════════════
//  INVITE DTOs
// ═══════════════════════════════════════════════════

public record CreateInviteRequest(
    [property: Range(1, 500)] int MaxUses = 1,
    [property: Range(1, 365)] int ExpiryDays = 7,
    [property: MaxLength(20)] string InviteType = "multi"
);

public record JoinRequest(
    [property: Required, MaxLength(64)] string InviteCode,
    [property: Required, MaxLength(100)] string OrgSlug,
    [property: Required, MinLength(2), MaxLength(100)] string Name,
    [property: Required, EmailAddress, MaxLength(255)] string Email,
    [property: Required, MinLength(8), MaxLength(128)] string Password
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

// ═══════════════════════════════════════════════════
//  ORG DTOs
// ═══════════════════════════════════════════════════

public record OrgResponse(
    Guid Id,
    string Name,
    string Slug,
    int SeatLimit,
    int SeatsUsed,
    DateTime CreatedAt
);

public record UpdateSeatLimitRequest(
    [property: Range(1, 500)] int NewSeatLimit
);

public record RegisterOrgRequest(
    [property: Required, MinLength(2), MaxLength(120)] string OrgName,
    [property: Required, MinLength(2), MaxLength(100), RegularExpression("^[a-z0-9-]+$", ErrorMessage = "Slug must be lowercase alphanumeric with hyphens.")] string OrgSlug,
    [property: Required, MinLength(2), MaxLength(100)] string AdminName,
    [property: Required, EmailAddress, MaxLength(255)] string AdminEmail,
    [property: Required, MinLength(8), MaxLength(128)] string AdminPassword
);

// ═══════════════════════════════════════════════════
//  MEMBER DTOs
// ═══════════════════════════════════════════════════

public record MemberResponse(
    Guid Id,
    string Name,
    string Email,
    string Role,
    string Status,
    bool IsActive,
    DateTime JoinedAt
);

// ═══════════════════════════════════════════════════
//  APP DTOs
// ═══════════════════════════════════════════════════

public record AppResponse(
    Guid Id,
    string Name,
    string AppType,
    bool IsActive,
    DateTime CreatedAt
);

// ═══════════════════════════════════════════════════
//  CHANNEL DTOs
// ═══════════════════════════════════════════════════

public record CreateChannelRequest(
    [property: Required] Guid AppId,
    [property: Required, MinLength(1), MaxLength(120)] string Name,
    [property: MaxLength(30)] string ChannelType = "general",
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

// ═══════════════════════════════════════════════════
//  MESSAGE DTOs
// ═══════════════════════════════════════════════════

public record SendMessageRequest(
    [property: Required, MinLength(1), MaxLength(8000)] string Content,
    [property: MaxLength(30)] string ContentType = "text",
    Guid? ReplyToId = null
);

public record MessageResponse(
    Guid Id,
    Guid ChannelId,
    Guid? SenderId,
    string? SenderName,
    Guid? ReplyToId,
    string? Content,
    string ContentType,
    bool IsEdited,
    bool IsDeleted,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    List<AttachmentResponse>? Attachments,
    List<ReactionResponse>? Reactions,
    object? Metadata = null
);

public record AttachmentResponse(Guid Id, string FileName, string FileType, int? FileSizeKb);

public record ReactionResponse(Guid Id, string Emoji, Guid OrgMemberId, string? MemberName);

// ═══════════════════════════════════════════════════
//  REACTION DTOs
// ═══════════════════════════════════════════════════

public record AddReactionRequest(
    [property: Required, MinLength(1), MaxLength(32)] string Emoji
);

// ═══════════════════════════════════════════════════
//  AUDIT LOG DTOs
// ═══════════════════════════════════════════════════

public record AuditLogResponse(
    Guid Id,
    Guid? ActorId,
    string? ActorName,
    string Action,
    string? TargetType,
    Guid? TargetId,
    DateTime CreatedAt
);
