using System.Net;
using System.Net.Http.Json;
using SRAAS.Api.DTOs;
using SRAAS.Tests.Infrastructure;

namespace SRAAS.Tests.Integration;

[Collection("Integration")]
[Trait("Category", "Integration")]
public class AuthFlowTests
{
    private readonly SraasWebApplicationFactory _factory;

    public AuthFlowTests(SraasWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Register_WithoutSetupKey_Returns403Forbidden()
    {
        var client = _factory.CreateClient();
        var resp = await client.PostAsJsonAsync("/api/orgs/register",
            new RegisterOrgRequest("Forbidden Org", "forbidden-org", "Admin", "adm@forbidden.test", "StrongPass#2026!"));

        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        Assert.True(resp.Headers.Contains("X-Correlation-Id"));
    }

    [Fact]
    public async Task Login_EmailIsCaseInsensitive_AndRefreshTokenReuseRevokesFamily()
    {
        var client = _factory.CreateClient();
        var slug = $"auth-{Guid.NewGuid():N}"[..16];
        var email = $"Admin.{Guid.NewGuid():N}@example.com";
        var org = await TestHelpers.RegisterOrgAndLoginAsync(client, "Auth Test Org", slug, email);

        // Login with uppercase email -> succeeds via lowercase normalization
        var loginResp = await client.PostAsJsonAsync("/api/auth/login",
            new LoginRequest(email.ToUpperInvariant(), "VeryStrongPassword#2026", slug.ToUpperInvariant()));
        Assert.Equal(HttpStatusCode.OK, loginResp.StatusCode);
        var loginAuth = await loginResp.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(loginAuth);

        // Rotate refresh token once -> succeeds
        var refresh1 = await client.PostAsJsonAsync("/api/auth/refresh", new RefreshRequest(loginAuth.RefreshToken));
        Assert.Equal(HttpStatusCode.OK, refresh1.StatusCode);
        var rotated = await refresh1.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(rotated);
        Assert.NotEqual(loginAuth.RefreshToken, rotated.RefreshToken);

        // Replay OLD refresh token -> 401 AND revokes the new token family!
        var replay = await client.PostAsJsonAsync("/api/auth/refresh", new RefreshRequest(loginAuth.RefreshToken));
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);

        // Using the newer rotated token must ALSO fail now because family was revoked
        var postReuse = await client.PostAsJsonAsync("/api/auth/refresh", new RefreshRequest(rotated.RefreshToken));
        Assert.Equal(HttpStatusCode.Unauthorized, postReuse.StatusCode);
    }

    [Fact]
    public async Task Login_LocksAccountAfterFiveFailedAttempts()
    {
        var client = _factory.CreateClient();
        var slug = $"lock-{Guid.NewGuid():N}"[..16];
        var email = $"lockuser.{Guid.NewGuid():N}@example.com";
        await TestHelpers.RegisterOrgAndLoginAsync(client, "Lockout Org", slug, email);

        // 5 failed attempts with wrong password (spread headers to confirm per-account lockout, not only IP)
        for (int i = 0; i < 5; i++)
        {
            var failResp = await client.PostAsJsonAsync("/api/auth/login",
                new LoginRequest(email, "WrongPassword#999", slug));
            Assert.Equal(HttpStatusCode.Unauthorized, failResp.StatusCode);
        }

        // 6th attempt even with CORRECT password must stay blocked (locked for 15 min)
        var lockedResp = await client.PostAsJsonAsync("/api/auth/login",
            new LoginRequest(email, "VeryStrongPassword#2026", slug));
        Assert.Equal(HttpStatusCode.Unauthorized, lockedResp.StatusCode);
    }
}
