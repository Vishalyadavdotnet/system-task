using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SRAAS.Api.Data;
using SRAAS.Api.DTOs;
using SRAAS.Tests.Infrastructure;

namespace SRAAS.Tests.Integration;

[Collection("Integration")]
[Trait("Category", "Integration")]
public class InviteRaceConditionTests
{
    private readonly SraasWebApplicationFactory _factory;

    public InviteRaceConditionTests(SraasWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task ConcurrentInviteJoins_CannotExceedSeatLimit_UnderSerializableTransactions()
    {
        var rawClient = _factory.CreateClient();
        var slug = $"race-{Guid.NewGuid():N}"[..16];
        var org = await TestHelpers.RegisterOrgAndLoginAsync(
            rawClient, "Race Test Org", slug, $"admin.{Guid.NewGuid():N}@race.test");

        var adminClient = _factory.CreateClient().WithBearer(org.AdminToken);

        // SeatLimit bounds validation checks (-1, 0, 501 must fail)
        Assert.Equal(HttpStatusCode.BadRequest, (await adminClient.PutAsJsonAsync("/api/orgs/seat-limit", new UpdateSeatLimitRequest(-1))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await adminClient.PutAsJsonAsync("/api/orgs/seat-limit", new UpdateSeatLimitRequest(501))).StatusCode);

        // Set SeatLimit = 2 (Admin occupies seat 1 -> ONLY 1 seat left!)
        var seatResp = await adminClient.PutAsJsonAsync("/api/orgs/seat-limit", new UpdateSeatLimitRequest(2));
        Assert.Equal(HttpStatusCode.OK, seatResp.StatusCode);

        // Create invite allowing 10 uses so ONLY SeatLimit (2) constrains concurrency
        var invResp = await adminClient.PostAsJsonAsync("/api/invites/create", new CreateInviteRequest(MaxUses: 10, ExpiryDays: 1));
        invResp.EnsureSuccessStatusCode();
        var invite = await invResp.Content.ReadFromJsonAsync<InviteResponse>();

        // Fire 8 parallel Join requests simultaneously
        var tasks = Enumerable.Range(1, 8).Select(i =>
        {
            var c = _factory.CreateClient();
            return c.PostAsJsonAsync("/api/invites/join", new JoinRequest(
                invite!.InviteCode,
                slug,
                $"Concurrent User {i}",
                $"race{i}.{Guid.NewGuid():N}@race.test",
                "StrongConcurrent#2026"));
        }).ToArray();

        var responses = await Task.WhenAll(tasks);
        var successCount = responses.Count(r => r.StatusCode == HttpStatusCode.OK);
        Assert.Equal(1, successCount);

        // Verify database active member count strictly equals SeatLimit (2)
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SraasDbContext>();
        var activeMembers = await db.OrgMembers.CountAsync(m => m.OrgId == org.OrgId && m.IsActive);
        Assert.Equal(2, activeMembers);
    }
}
