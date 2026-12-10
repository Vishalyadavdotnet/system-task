using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using SRAAS.Api.DTOs;

namespace SRAAS.Tests.Infrastructure;

public static class TestHelpers
{
    public record SeededOrg(Guid OrgId, string Slug, string WebhookKey, string AdminEmail, string AdminToken, string AdminRefreshToken);

    public static async Task<SeededOrg> RegisterOrgAndLoginAsync(
        HttpClient client,
        string orgName,
        string slug,
        string adminEmail,
        string password = "VeryStrongPassword#2026")
    {
        using var regReq = new HttpRequestMessage(HttpMethod.Post, "/api/orgs/register")
        {
            Content = JsonContent.Create(new RegisterOrgRequest(orgName, slug, "Org Admin", adminEmail, password))
        };
        regReq.Headers.Add("x-setup-key", "TestSetupKey123!");

        var regResp = await client.SendAsync(regReq);
        regResp.EnsureSuccessStatusCode();
        var regJson = await regResp.Content.ReadFromJsonAsync<JsonElement>();

        var orgId = regJson.GetProperty("orgId").GetGuid();
        var webhookKey = regJson.GetProperty("webhookKey").GetString()!;

        var loginResp = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(adminEmail, password, slug));
        loginResp.EnsureSuccessStatusCode();
        var auth = await loginResp.Content.ReadFromJsonAsync<AuthResponse>();

        return new SeededOrg(orgId, slug, webhookKey, adminEmail, auth!.AccessToken, auth.RefreshToken);
    }

    public static HttpClient WithBearer(this HttpClient client, string token)
    {
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }
}
