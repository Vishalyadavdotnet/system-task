using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SRAAS.Api.Data;
using SRAAS.Api.DTOs;
using SRAAS.Api.Entities;
using SRAAS.Api.Enums;
using SRAAS.Tests.Infrastructure;

namespace SRAAS.Tests.Integration;

[Collection("Integration")]
[Trait("Category", "Integration")]
public class QueryPerformanceAndPaginationTests
{
    private readonly SraasWebApplicationFactory _factory;

    public QueryPerformanceAndPaginationTests(SraasWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task ListChannels_And_ListDevices_PaginateInSql_WithHeadersAndCorrectOrdering()
    {
        var rawClient = _factory.CreateClient();
        var slug = $"page-{Guid.NewGuid():N}"[..16];
        var org = await TestHelpers.RegisterOrgAndLoginAsync(
            rawClient, "Pagination Org", slug, $"admin.{Guid.NewGuid():N}@page.test");

        var baseTime = DateTimeOffset.UtcNow.AddMinutes(-30);

        // Seed 3 devices and 4 channels across different timestamps
        var payloads = new[]
        {
            new { dev = "dev-1", name = "Phone 1", chat = "Chat Oldest", msg = "M1", ts = baseTime.AddMinutes(1).ToUnixTimeMilliseconds() },
            new { dev = "dev-1", name = "Phone 1", chat = "Chat Second", msg = "M2", ts = baseTime.AddMinutes(2).ToUnixTimeMilliseconds() },
            new { dev = "dev-2", name = "Phone 2", chat = "Chat Third", msg = "M3", ts = baseTime.AddMinutes(3).ToUnixTimeMilliseconds() },
            new { dev = "dev-3", name = "Phone 3", chat = "Chat Latest", msg = "M4", ts = baseTime.AddMinutes(4).ToUnixTimeMilliseconds() }
        };

        foreach (var p in payloads)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/whatsapp/sync")
            {
                Content = JsonContent.Create(new
                {
                    org_slug = slug,
                    device_id = p.dev,
                    device_name = p.name,
                    messages = new[]
                    {
                        new { chat = p.chat, sender = "User", message = p.msg, time = p.ts, is_outgoing = false }
                    }
                })
            };
            req.Headers.Add("x-api-key", org.WebhookKey);
            (await rawClient.SendAsync(req)).EnsureSuccessStatusCode();
        }

        var adminClient = _factory.CreateClient().WithBearer(org.AdminToken);
        var apps = await adminClient.GetFromJsonAsync<List<AppResponse>>("/api/apps");
        var appId = Assert.Single(apps!).Id;

        // Paginate channels: page 1 (size 2)
        var chPage1Resp = await adminClient.GetAsync($"/api/apps/{appId}/channels?page=1&pageSize=2");
        Assert.Equal(HttpStatusCode.OK, chPage1Resp.StatusCode);
        Assert.Equal("4", chPage1Resp.Headers.GetValues("X-Total-Count").Single());
        Assert.Equal("2", chPage1Resp.Headers.GetValues("X-Total-Pages").Single());
        Assert.Equal("true", chPage1Resp.Headers.GetValues("X-Has-More").Single());

        var chPage1 = await chPage1Resp.Content.ReadFromJsonAsync<List<ChannelResponse>>();
        Assert.Equal(2, chPage1!.Count);
        Assert.Equal("Chat Latest", chPage1[0].Name);
        Assert.Equal("Chat Third", chPage1[1].Name);

        // Page 2 (size 2)
        var chPage2Resp = await adminClient.GetAsync($"/api/apps/{appId}/channels?page=2&pageSize=2");
        Assert.Equal(HttpStatusCode.OK, chPage2Resp.StatusCode);
        Assert.Equal("false", chPage2Resp.Headers.GetValues("X-Has-More").Single());

        var chPage2 = await chPage2Resp.Content.ReadFromJsonAsync<List<ChannelResponse>>();
        Assert.Equal(2, chPage2!.Count);
        Assert.Equal("Chat Second", chPage2[0].Name);
        Assert.Equal("Chat Oldest", chPage2[1].Name);

        // Paginate devices: page 1 (size 2) & verify counts
        var devPage1Resp = await adminClient.GetAsync("/api/devices?page=1&pageSize=2");
        Assert.Equal(HttpStatusCode.OK, devPage1Resp.StatusCode);
        Assert.Equal("3", devPage1Resp.Headers.GetValues("X-Total-Count").Single());
        Assert.Equal("true", devPage1Resp.Headers.GetValues("X-Has-More").Single());
        var devPage1 = await devPage1Resp.Content.ReadFromJsonAsync<List<System.Text.Json.JsonElement>>();
        Assert.Equal(2, devPage1!.Count);

        var devPage2Resp = await adminClient.GetAsync("/api/devices?page=2&pageSize=2");
        Assert.Equal(HttpStatusCode.OK, devPage2Resp.StatusCode);
        Assert.Equal("false", devPage2Resp.Headers.GetValues("X-Has-More").Single());
        var devPage2 = await devPage2Resp.Content.ReadFromJsonAsync<List<System.Text.Json.JsonElement>>();
        var allDevices = devPage1.Concat(devPage2!).ToList();
        Assert.Equal(3, allDevices.Count);

        var phone1 = Assert.Single(allDevices, d => d.GetProperty("deviceName").GetString() == "Phone 1");
        Assert.Equal(2, phone1.GetProperty("channelCount").GetInt32());
        Assert.Equal(2, phone1.GetProperty("messageCount").GetInt32());
    }

    [Fact]
    public async Task GetMessages_CursorPagination_HandlesIdenticalTimestampsViaTieBreaker()
    {
        var rawClient = _factory.CreateClient();
        var slug = $"curs-{Guid.NewGuid():N}"[..16];
        var org = await TestHelpers.RegisterOrgAndLoginAsync(
            rawClient, "Cursor Org", slug, $"admin.{Guid.NewGuid():N}@cursor.test");

        var adminClient = _factory.CreateClient().WithBearer(org.AdminToken);

        Guid channelId;
        var identicalTime = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SraasDbContext>();
            var app = new App { OrgId = org.OrgId, Name = "WhatsApp", AppType = AppTypeEnum.Chat };
            var ch = new Channel { OrgId = org.OrgId, App = app, Name = "Same Timestamp Chat", ChannelType = ChannelTypeEnum.Group };
            db.Apps.Add(app);
            db.Channels.Add(ch);

            for (var i = 1; i <= 4; i++)
            {
                db.Messages.Add(new Message
                {
                    OrgId = org.OrgId,
                    Channel = ch,
                    Content = $"Batch msg {i}",
                    ContentType = ContentTypeEnum.Text,
                    CreatedAt = identicalTime,
                    UpdatedAt = identicalTime
                });
            }

            await db.SaveChangesAsync();
            channelId = ch.Id;
        }

        // Page 1 (limit=2)
        var p1Resp = await adminClient.GetAsync($"/api/channels/{channelId}/messages?limit=2");
        Assert.Equal(HttpStatusCode.OK, p1Resp.StatusCode);
        Assert.Equal("true", p1Resp.Headers.GetValues("X-Has-More").Single());
        var nextCursor = p1Resp.Headers.GetValues("X-Next-Cursor").Single();
        var p1Msgs = await p1Resp.Content.ReadFromJsonAsync<List<MessageResponse>>();
        Assert.Equal(2, p1Msgs!.Count);

        // Page 2 using cursor
        var p2Resp = await adminClient.GetAsync($"/api/channels/{channelId}/messages?limit=2&before={nextCursor}");
        Assert.Equal(HttpStatusCode.OK, p2Resp.StatusCode);
        Assert.Equal("false", p2Resp.Headers.GetValues("X-Has-More").Single());
        Assert.False(p2Resp.Headers.Contains("X-Next-Cursor"));
        var p2Msgs = await p2Resp.Content.ReadFromJsonAsync<List<MessageResponse>>();
        Assert.Equal(2, p2Msgs!.Count);

        var combinedIds = p1Msgs.Concat(p2Msgs).Select(m => m.Id).Distinct().ToList();
        Assert.Equal(4, combinedIds.Count);
    }

    [Fact]
    public async Task PostgresExplain_UsesCreatedIndexes_ForMessagesChannelsAndDevices()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SraasDbContext>();

        var conn = db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
            await conn.OpenAsync();

        await using var tx = await conn.BeginTransactionAsync();

        // Force planner to reveal whether index scans are viable on small CI datasets
        await using (var setCmd = conn.CreateCommand())
        {
            setCmd.Transaction = tx;
            setCmd.CommandText = "SET LOCAL enable_seqscan = off;";
            await setCmd.ExecuteNonQueryAsync();
        }

        async Task<string> ExplainAsync(string sql)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"EXPLAIN {sql}";
            var lines = new List<string>();
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                lines.Add(reader.GetString(0));
            return string.Join('\n', lines);
        }

        var msgPlan = await ExplainAsync(
            "SELECT id, content, created_at FROM messages WHERE channel_id = '00000000-0000-0000-0000-000000000001' AND is_deleted = false ORDER BY created_at DESC, id DESC LIMIT 50");
        Assert.Contains("idx_messages_channel_created_id", msgPlan);

        var chPlan = await ExplainAsync(
            "SELECT id, name FROM channels WHERE org_id = '00000000-0000-0000-0000-000000000001' AND app_id = '00000000-0000-0000-0000-000000000002'");
        Assert.Contains("idx_channels_org_app_device", chPlan);

        var devPlan = await ExplainAsync(
            "SELECT id, device_name, last_seen_at FROM devices WHERE org_id = '00000000-0000-0000-0000-000000000001' ORDER BY last_seen_at DESC, id DESC LIMIT 50");
        Assert.Contains("idx_devices_org_last_seen", devPlan);

        await tx.RollbackAsync();
    }
}
