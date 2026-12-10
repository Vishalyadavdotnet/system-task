using System.ComponentModel.DataAnnotations;

namespace SRAAS.Api.DTOs;

public record SendMessageRequest(
    [Required, MinLength(1), MaxLength(8000)] string Content,
    [MaxLength(30)] string ContentType = "text",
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

public record AddReactionRequest(
    [Required, MinLength(1), MaxLength(32)] string Emoji
);
