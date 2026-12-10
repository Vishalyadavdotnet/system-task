using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;

namespace SRAAS.Api.DTOs;

public class SyncMessageDto
{
    [JsonPropertyName("chat")]
    public string Chat { get; set; } = string.Empty;

    [JsonPropertyName("sender")]
    public string Sender { get; set; } = string.Empty;

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    [JsonPropertyName("time")]
    public long Time { get; set; }

    [JsonPropertyName("is_outgoing")]
    public bool IsOutgoing { get; set; } = false;

    [JsonPropertyName("reply_to_content")]
    public string? ReplyToContent { get; set; }

    [JsonPropertyName("platform")]
    public string? Platform { get; set; }
}

public class SyncRequestDto
{
    [JsonPropertyName("org_slug")]
    public string? OrgSlug { get; set; }

    [JsonPropertyName("platform")]
    public string? Platform { get; set; }

    [JsonPropertyName("device_id")]
    public string? DeviceId { get; set; }

    [JsonPropertyName("device_name")]
    public string? DeviceName { get; set; }

    [JsonPropertyName("messages")]
    public List<SyncMessageDto> Messages { get; set; } = new();
}

public record WhatsAppMediaUploadCommand(
    IFormFile? File,
    string? OrgSlug,
    string? DeviceId,
    string? DeviceName,
    string? ChatName,
    string? SenderName,
    string? Caption,
    bool IsOutgoing,
    long TimestampMs,
    string? ApiKey
);

public record WebhookOperationResult(int StatusCode, object Payload);
