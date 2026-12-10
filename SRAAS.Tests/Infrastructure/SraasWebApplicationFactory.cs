using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using SRAAS.Api.Data;
using SRAAS.Api.Enums;
using SRAAS.Api.Services;
using Testcontainers.PostgreSql;

namespace SRAAS.Tests.Infrastructure;

public class SraasWebApplicationFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private PostgreSqlContainer? _postgres;
    public FakeSupabaseStorageService FakeStorage { get; } = new();
    public string ConnectionString { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        var externalConn = Environment.GetEnvironmentVariable("SRAAS_TEST_POSTGRES_CONN");
        if (!string.IsNullOrWhiteSpace(externalConn))
        {
            ConnectionString = externalConn;
        }
        else
        {
            _postgres = new PostgreSqlBuilder("postgres:16-alpine")
                .WithDatabase("sraas_test")
                .WithUsername("postgres")
                .WithPassword("postgres")
                .Build();
            await _postgres.StartAsync();
            ConnectionString = _postgres.GetConnectionString();
        }

        // Pre-create EF Core schema & enums before Program startup DDL runs
        var optionsBuilder = new DbContextOptionsBuilder<SraasDbContext>();
        optionsBuilder.UseNpgsql(ConnectionString, npgsql =>
        {
            npgsql.MapEnum<AppTypeEnum>("app_type_enum");
            npgsql.MapEnum<MemberRoleEnum>("member_role_enum");
            npgsql.MapEnum<MemberStatusEnum>("member_status_enum");
            npgsql.MapEnum<InviteTypeEnum>("invite_type_enum");
            npgsql.MapEnum<ChannelTypeEnum>("channel_type_enum");
            npgsql.MapEnum<ContentTypeEnum>("content_type_enum");
        });

        await using var db = new SraasDbContext(optionsBuilder.Options);
        await db.Database.EnsureDeletedAsync();
        await db.Database.EnsureCreatedAsync();

        await db.Database.ExecuteSqlRawAsync("""
            CREATE EXTENSION IF NOT EXISTS "pgcrypto";
            CREATE UNIQUE INDEX IF NOT EXISTS idx_org_members_org_lower_email ON org_members (org_id, lower(email));
        """);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = ConnectionString,
                ["Jwt:Issuer"] = "SRAAS.Api",
                ["Jwt:Audience"] = "SRAAS.Client",
                ["Jwt:Secret"] = "IntegrationTestSuperSecretKeyMinimum32Chars!!",
                ["AllowedHosts"] = "*",
                ["Security:AllowPublicRegister"] = "false",
                ["Security:SetupKey"] = "TestSetupKey123!",
                ["Supabase:Url"] = "https://supabase.test.local",
                ["Supabase:ServiceKey"] = "test-service-key",
                ["Supabase:Bucket"] = "whatsapp-media",
            });
        });

        builder.ConfigureServices(services =>
        {
            services.RemoveAll<ISupabaseStorageService>();
            services.AddSingleton<ISupabaseStorageService>(FakeStorage);

            // Prevent shared in-memory TestServer IP rate limits from blocking parallel integration tests
            services.PostConfigure<AspNetCoreRateLimit.IpRateLimitOptions>(opts =>
            {
                foreach (var rule in opts.GeneralRules)
                {
                    rule.Limit = 10000;
                }
            });
        });
    }

    public new async Task DisposeAsync()
    {
        await base.DisposeAsync();
        if (_postgres != null)
            await _postgres.DisposeAsync();
    }
}

[CollectionDefinition("Integration")]
public class IntegrationTestCollection : ICollectionFixture<SraasWebApplicationFactory>
{
}
