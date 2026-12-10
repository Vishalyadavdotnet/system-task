using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using SRAAS.Api.DTOs;
using SRAAS.Tests.Infrastructure;

namespace SRAAS.Tests.Integration;

[Collection("Integration")]
[Trait("Category", "Integration")]
public class TenantIsolationTests
{
    private readonly SraasWebApplicationFactory _factory;
    private static readonly byte[] MinimalPngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aWAAAAABJRU5ErkJggg==");

    public TenantIsolationTests(SraasWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task OrgA_CannotAccess_OrgB_AppsChannelsMessagesFilesOrDevices()
    {
        var rawClient = _factory.CreateClient();
        var orgA = await TestHelpers.RegisterOrgAndLoginAsync(
            rawClient, "Org Alpha", $"alpha-{Guid.NewGuid():N}"[..16], $"a.{Guid.NewGuid():N}@alpha.test");
        var orgB = await TestHelpers.RegisterOrgAndLoginAsync(
            rawClient, "Org Beta", $"beta-{Guid.NewGuid():N}"[..16], $"b.{Guid.NewGuid():N}@beta.test");

        // Sync message + attachment into Org B via webhook
        using var syncReq = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/whatsapp/sync")
        {
            Content = JsonContent.Create(new
            {
                org_slug = orgB.Slug,
                device_id = "beta-device-1",
                device_name = "Beta Phone",
                messages = new[]
                {
                    new { chat = "Secret Beta Chat", sender = "Beta Contact", message = "Confidential Beta Data", time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), is_outgoing = false }
                }
            })
        };
        syncReq.Headers.Add("x-api-key", orgB.WebhookKey);
        var syncResp = await rawClient.SendAsync(syncReq);
        Assert.Equal(HttpStatusCode.OK, syncResp.StatusCode);

        // Fetch Org B app, channel, message as Org B admin
        var clientB = _factory.CreateClient().WithBearer(orgB.AdminToken);
        var appsB = await clientB.GetFromJsonAsync<List<AppResponse>>("/api/apps");
        var appB = Assert.Single(appsB!);
        var channelsB = await clientB.GetFromJsonAsync<List<ChannelResponse>>($"/api/apps/{appB.Id}/channels");
        var chB = Assert.Single(channelsB!);
        var msgsB = await clientB.GetFromJsonAsync<List<MessageResponse>>($"/api/channels/{chB.Id}/messages");
        var msgB = Assert.Single(msgsB!);

        // Upload PNG attachment to Org B message
        using var mp = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(MinimalPngBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        mp.Add(fileContent, "file", "secret.png");
        var uploadBResp = await clientB.PostAsync($"/api/files/upload?messageId={msgB.Id}", mp);
        Assert.Equal(HttpStatusCode.OK, uploadBResp.StatusCode);
        var attB = await uploadBResp.Content.ReadFromJsonAsync<AttachmentResponse>();

        // Also seed a channel in Org A so we can test cross-org cursor injection
        using var syncReqA = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/whatsapp/sync")
        {
            Content = JsonContent.Create(new
            {
                org_slug = orgA.Slug,
                device_id = "alpha-device-1",
                device_name = "Alpha Phone",
                messages = new[]
                {
                    new { chat = "Alpha Chat", sender = "Alpha Contact", message = "Hello Alpha", time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), is_outgoing = false }
                }
            })
        };
        syncReqA.Headers.Add("x-api-key", orgA.WebhookKey);
        (await rawClient.SendAsync(syncReqA)).EnsureSuccessStatusCode();

        var clientA = _factory.CreateClient().WithBearer(orgA.AdminToken);
        var appsA = await clientA.GetFromJsonAsync<List<AppResponse>>("/api/apps");
        var chA = Assert.Single((await clientA.GetFromJsonAsync<List<ChannelResponse>>($"/api/apps/{appsA![0].Id}/channels"))!);

        // Assert Org A CANNOT see Org B devices
        var devicesA = await clientA.GetFromJsonAsync<List<System.Text.Json.JsonElement>>("/api/devices");
        Assert.Single(devicesA!);
        Assert.Equal("Alpha Phone", devicesA![0].GetProperty("deviceName").GetString());

        // Assert Org A CANNOT read Org B channels or messages
        var crossChannels = await clientA.GetFromJsonAsync<List<ChannelResponse>>($"/api/apps/{appB.Id}/channels");
        Assert.Empty(crossChannels!);
        Assert.Equal(HttpStatusCode.NotFound, (await clientA.GetAsync($"/api/channels/{chB.Id}/messages")).StatusCode);

        // Assert Org A CANNOT send/delete/react/upload/download against Org B resources
        Assert.Equal(HttpStatusCode.NotFound, (await clientA.PostAsJsonAsync($"/api/messages?channelId={chB.Id}", new SendMessageRequest("Inject"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await clientA.DeleteAsync($"/api/messages/{msgB.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await clientA.PostAsJsonAsync($"/api/messages/{msgB.Id}/reactions", new AddReactionRequest("👍"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await clientA.GetAsync($"/api/files/{attB!.Id}/url")).StatusCode);

        using var mpCross = new MultipartFormDataContent();
        mpCross.Add(new ByteArrayContent(MinimalPngBytes), "file", "spoof.png");
        Assert.Equal(HttpStatusCode.NotFound, (await clientA.PostAsync($"/api/files/upload?messageId={msgB.Id}", mpCross)).StatusCode);

        // Assert cross-org cursor rejection on GetMessages
        Assert.Equal(HttpStatusCode.BadRequest, (await clientA.GetAsync($"/api/channels/{chA.Id}/messages?before={msgB.Id}")).StatusCode);

        // Assert page=0 pagination clamping on AuditLogs does not throw 500
        Assert.Equal(HttpStatusCode.OK, (await clientA.GetAsync("/api/audit-logs?page=0")).StatusCode);
    }
}
