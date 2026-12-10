using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using SRAAS.Api.DTOs;
using SRAAS.Tests.Infrastructure;

namespace SRAAS.Tests.Integration;

[Collection("Integration")]
[Trait("Category", "Integration")]
public class WebhookAuthTests
{
    private readonly SraasWebApplicationFactory _factory;
    private static readonly byte[] MinimalPngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aWAAAAABJRU5ErkJggg==");

    public WebhookAuthTests(SraasWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Webhook_ValidatesPerOrgHashedKey_Rotation_AndMediaSpoofing()
    {
        var rawClient = _factory.CreateClient();
        var slug1 = $"wh1-{Guid.NewGuid():N}"[..16];
        var slug2 = $"wh2-{Guid.NewGuid():N}"[..16];
        var org1 = await TestHelpers.RegisterOrgAndLoginAsync(rawClient, "Webhook One", slug1, $"w1.{Guid.NewGuid():N}@wh.test");
        var org2 = await TestHelpers.RegisterOrgAndLoginAsync(rawClient, "Webhook Two", slug2, $"w2.{Guid.NewGuid():N}@wh.test");

        var payload = new
        {
            org_slug = slug1,
            device_id = "dev-x1",
            device_name = "Pixel 9",
            messages = new[]
            {
                new { chat = "Ops Chat", sender = "Ops", message = "Status OK", time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), is_outgoing = false }
            }
        };

        // Missing API key -> 401
        Assert.Equal(HttpStatusCode.Unauthorized, (await rawClient.PostAsJsonAsync("/api/webhooks/whatsapp/sync", payload)).StatusCode);

        // Old global fallback key -> 401
        using (var badReq = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/whatsapp/sync") { Content = JsonContent.Create(payload) })
        {
            badReq.Headers.Add("x-api-key", "SRAAS_SECRET_WEBHOOK_KEY_123");
            Assert.Equal(HttpStatusCode.Unauthorized, (await rawClient.SendAsync(badReq)).StatusCode);
        }

        // Cross-org key (Org2 key on Org1 slug) -> 401
        using (var crossReq = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/whatsapp/sync") { Content = JsonContent.Create(payload) })
        {
            crossReq.Headers.Add("x-api-key", org2.WebhookKey);
            Assert.Equal(HttpStatusCode.Unauthorized, (await rawClient.SendAsync(crossReq)).StatusCode);
        }

        // Valid Org1 key -> 200 OK
        using (var goodReq = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/whatsapp/sync") { Content = JsonContent.Create(payload) })
        {
            goodReq.Headers.Add("x-api-key", org1.WebhookKey);
            Assert.Equal(HttpStatusCode.OK, (await rawClient.SendAsync(goodReq)).StatusCode);
        }

        // Rotate Org1 key -> old key immediately stops working, new key works!
        var admin1 = _factory.CreateClient().WithBearer(org1.AdminToken);
        var rotateResp = await admin1.PostAsync("/api/orgs/webhook-key", null);
        rotateResp.EnsureSuccessStatusCode();
        var rotatedKey = (await rotateResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("webhookKey").GetString()!;
        Assert.NotEqual(org1.WebhookKey, rotatedKey);

        using (var staleReq = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/whatsapp/sync") { Content = JsonContent.Create(payload) })
        {
            staleReq.Headers.Add("x-api-key", org1.WebhookKey);
            Assert.Equal(HttpStatusCode.Unauthorized, (await rawClient.SendAsync(staleReq)).StatusCode);
        }

        // Media upload with rotated key + valid PNG -> 200 OK
        using (var mediaReq = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/whatsapp/media"))
        {
            mediaReq.Headers.Add("x-api-key", rotatedKey);
            var form = new MultipartFormDataContent();
            form.Add(new StringContent(slug1), "orgSlug");
            form.Add(new StringContent("dev-x1"), "deviceId");
            form.Add(new StringContent("Pixel 9"), "deviceName");
            form.Add(new StringContent("Ops Chat"), "chatName");
            var pngContent = new ByteArrayContent(MinimalPngBytes);
            pngContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            form.Add(pngContent, "file", "photo.png");
            mediaReq.Content = form;

            var mediaResp = await rawClient.SendAsync(mediaReq);
            Assert.Equal(HttpStatusCode.OK, mediaResp.StatusCode);
        }

        // Reject spoofed ZIP/APK claiming to be a DOCX on /api/files/upload
        var apps = await admin1.GetFromJsonAsync<List<AppResponse>>("/api/apps");
        var channels = await admin1.GetFromJsonAsync<List<ChannelResponse>>($"/api/apps/{apps![0].Id}/channels");
        var msgs = await admin1.GetFromJsonAsync<List<MessageResponse>>($"/api/channels/{channels![0].Id}/messages");

        byte[] fakeZipNotDocx = [0x50, 0x4B, 0x03, 0x04, 0x14, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
        using var spoofForm = new MultipartFormDataContent();
        spoofForm.Add(new ByteArrayContent(fakeZipNotDocx), "file", "malware.docx");
        var spoofResp = await admin1.PostAsync($"/api/files/upload?messageId={msgs![0].Id}", spoofForm);
        Assert.Equal(HttpStatusCode.BadRequest, spoofResp.StatusCode);
    }
}
