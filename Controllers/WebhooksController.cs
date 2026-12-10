using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SRAAS.Api.DTOs;
using SRAAS.Api.Services;

namespace SRAAS.Api.Controllers;

[ApiController]
[Route("api/webhooks")]
public class WebhooksController : ControllerBase
{
    private readonly IWhatsAppSyncService _syncService;

    public WebhooksController(IWhatsAppSyncService syncService)
    {
        _syncService = syncService;
    }

    [HttpPost("whatsapp/sync")]
    [HttpPost("sync")]
    [AllowAnonymous]
    public async Task<IActionResult> SyncWhatsAppMessages(
        [FromBody] SyncRequestDto request,
        [FromHeader(Name = "x-api-key")] string? apiKey,
        CancellationToken ct)
    {
        var result = await _syncService.SyncMessagesAsync(request, apiKey, ct);
        return StatusCode(result.StatusCode, result.Payload);
    }

    [HttpPost("whatsapp/media")]
    [AllowAnonymous]
    [RequestSizeLimit(10 * 1024 * 1024)]
    public async Task<IActionResult> UploadWhatsAppMedia(
        [FromForm] IFormFile file,
        [FromForm] string? orgSlug,
        [FromForm] string? deviceId,
        [FromForm] string? deviceName,
        [FromForm] string? chatName,
        [FromForm] string? senderName,
        [FromForm] string? caption,
        [FromForm] bool isOutgoing = false,
        [FromForm] long timestampMs = 0,
        [FromHeader(Name = "x-api-key")] string? apiKey = null,
        CancellationToken ct = default)
    {
        var command = new WhatsAppMediaUploadCommand(
            file, orgSlug, deviceId, deviceName, chatName,
            senderName, caption, isOutgoing, timestampMs, apiKey);

        var result = await _syncService.UploadMediaAsync(command, ct);
        return StatusCode(result.StatusCode, result.Payload);
    }
}
