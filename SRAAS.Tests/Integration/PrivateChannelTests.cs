using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using SRAAS.Api.Data;
using SRAAS.Api.DTOs;
using SRAAS.Api.Entities;
using SRAAS.Tests.Infrastructure;

namespace SRAAS.Tests.Integration;

[Collection("Integration")]
[Trait("Category", "Integration")]
public class PrivateChannelTests
{
    private readonly SraasWebApplicationFactory _factory;
    private static readonly byte[] MinimalPngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aWAAAAABJRU5ErkJggg==");

    public PrivateChannelTests(SraasWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task PrivateChannel_BlocksNonMember_AllowsExplicitMemberAndAdmin()
    {
        var rawClient = _factory.CreateClient();
        var slug = $"priv-{Guid.NewGuid():N}"[..16];
        var org = await TestHelpers.RegisterOrgAndLoginAsync(
            rawClient, "Private Channel Org", slug, $"admin.{Guid.NewGuid():N}@priv.test");

        var adminClient = _factory.CreateClient().WithBearer(org.AdminToken);

        // Seed app + public channel + private channel
        using var syncReq = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/whatsapp/sync")
        {
            Content = JsonContent.Create(new
            {
                org_slug = slug,
                messages = new[]
                {
                    new { chat = "Public Lobby", sender = "Someone", message = "Public hi", time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), is_outgoing = false }
                }
            })
        };
        syncReq.Headers.Add("x-api-key", org.WebhookKey);
        (await rawClient.SendAsync(syncReq)).EnsureSuccessStatusCode();

        var apps = await adminClient.GetFromJsonAsync<List<AppResponse>>("/api/apps");
        var appId = apps![0].Id;

        var pubChannels = await adminClient.GetFromJsonAsync<List<ChannelResponse>>($"/api/apps/{appId}/channels");
        var publicChannelId = pubChannels![0].Id;
        var pubMsgs = await adminClient.GetFromJsonAsync<List<MessageResponse>>($"/api/channels/{publicChannelId}/messages");
        var publicMsgId = pubMsgs![0].Id;

        // Admin creates a Private channel & posts message + attachment inside it
        var privResp = await adminClient.PostAsJsonAsync("/api/channels",
            new CreateChannelRequest(appId, "Executive Vault", "group", IsPrivate: true));
        privResp.EnsureSuccessStatusCode();
        var privateChannel = await privResp.Content.ReadFromJsonAsync<ChannelResponse>();

        var privMsgResp = await adminClient.PostAsJsonAsync($"/api/messages?channelId={privateChannel!.Id}",
            new SendMessageRequest("Top Secret Note"));
        privMsgResp.EnsureSuccessStatusCode();
        var privMsg = await privMsgResp.Content.ReadFromJsonAsync<MessageResponse>();

        // Verify ReplyToId from ANOTHER channel is rejected
        var badReplyResp = await adminClient.PostAsJsonAsync($"/api/messages?channelId={privateChannel.Id}",
            new SendMessageRequest("Cross channel reply", ReplyToId: publicMsgId));
        Assert.Equal(HttpStatusCode.BadRequest, badReplyResp.StatusCode);

        // Upload attachment to private message
        using var mp = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(MinimalPngBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        mp.Add(fileContent, "file", "secret.png");
        var privUpload = await adminClient.PostAsync($"/api/files/upload?messageId={privMsg!.Id}", mp);
        privUpload.EnsureSuccessStatusCode();
        var privAtt = await privUpload.Content.ReadFromJsonAsync<AttachmentResponse>();

        // Invite and join a regular Member (NOT added to Executive Vault)
        var invResp = await adminClient.PostAsJsonAsync("/api/invites/create", new CreateInviteRequest(MaxUses: 2, ExpiryDays: 1));
        invResp.EnsureSuccessStatusCode();
        var invite = await invResp.Content.ReadFromJsonAsync<InviteResponse>();

        var memberEmail = $"member.{Guid.NewGuid():N}@priv.test";
        var joinResp = await rawClient.PostAsJsonAsync("/api/invites/join",
            new JoinRequest(invite!.InviteCode, slug, "Regular Member", memberEmail, "MemberStrong#2026"));
        joinResp.EnsureSuccessStatusCode();

        var memLogin = await rawClient.PostAsJsonAsync("/api/auth/login",
            new LoginRequest(memberEmail, "MemberStrong#2026", slug));
        memLogin.EnsureSuccessStatusCode();
        var memAuth = await memLogin.Content.ReadFromJsonAsync<AuthResponse>();
        var memberClient = _factory.CreateClient().WithBearer(memAuth!.AccessToken);

        // Regular member sees ONLY Public Lobby in ListChannels
        var visibleToMember = await memberClient.GetFromJsonAsync<List<ChannelResponse>>($"/api/apps/{appId}/channels");
        Assert.Single(visibleToMember!);
        Assert.Equal(publicChannelId, visibleToMember![0].Id);

        // Non-member gets 403 Forbidden on ALL private channel endpoints
        Assert.Equal(HttpStatusCode.Forbidden, (await memberClient.GetAsync($"/api/channels/{privateChannel.Id}/messages")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await memberClient.GetAsync("/api/audit-logs")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await memberClient.PostAsJsonAsync($"/api/messages?channelId={privateChannel.Id}", new SendMessageRequest("Sneak"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await memberClient.PostAsJsonAsync($"/api/messages/{privMsg.Id}/reactions", new AddReactionRequest("👀"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await memberClient.GetAsync($"/api/files/{privAtt!.Id}/url")).StatusCode);

        using var mpNonMem = new MultipartFormDataContent();
        mpNonMem.Add(new ByteArrayContent(MinimalPngBytes), "file", "sneak.png");
        Assert.Equal(HttpStatusCode.Forbidden, (await memberClient.PostAsync($"/api/files/upload?messageId={privMsg.Id}", mpNonMem)).StatusCode);

        // Add member explicitly to private channel -> now allowed everywhere!
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SraasDbContext>();
            db.ChannelMembers.Add(new ChannelMember { ChannelId = privateChannel.Id, OrgMemberId = memAuth.Member!.Id });
            await db.SaveChangesAsync();
        }

        var visibleAfterAdd = await memberClient.GetFromJsonAsync<List<ChannelResponse>>($"/api/apps/{appId}/channels");
        Assert.Equal(2, visibleAfterAdd!.Count);
        Assert.Equal(HttpStatusCode.OK, (await memberClient.GetAsync($"/api/channels/{privateChannel.Id}/messages")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await memberClient.PostAsJsonAsync($"/api/messages?channelId={privateChannel.Id}", new SendMessageRequest("Allowed Reply", ReplyToId: privMsg.Id))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await memberClient.PostAsJsonAsync($"/api/messages/{privMsg.Id}/reactions", new AddReactionRequest("✅"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await memberClient.GetAsync($"/api/files/{privAtt.Id}/url")).StatusCode);
    }
}
