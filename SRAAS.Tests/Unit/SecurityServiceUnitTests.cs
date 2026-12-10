using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SRAAS.Api.Services;
using SRAAS.Tests.Infrastructure;

namespace SRAAS.Tests.Unit;

public class SecurityServiceUnitTests
{
    [Fact]
    public void PasswordService_HashesAndVerifiesWithArgon2()
    {
        var svc = new PasswordService();
        var hash = svc.Hash("UniqueStrongPass#2026");

        Assert.StartsWith("$argon2", hash);
        Assert.True(svc.Verify("UniqueStrongPass#2026", hash));
        Assert.False(svc.Verify("WrongPassword#2026", hash));
    }

    [Fact]
    public void Sha256FixedTimeEquals_MatchesCaseAndRejectsTamperedKey()
    {
        var key = "sraas_test_key_1234567890";
        var storedHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();

        var providedValid = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        var providedInvalid = SHA256.HashData(Encoding.UTF8.GetBytes(key + "x"));
        var storedBytes = Convert.FromHexString(storedHex);

        Assert.True(CryptographicOperations.FixedTimeEquals(providedValid, storedBytes));
        Assert.False(CryptographicOperations.FixedTimeEquals(providedInvalid, storedBytes));
    }

    [Fact]
    public async Task FakeStorage_UploadSignAndDeleteCycleWorks()
    {
        var fake = new FakeSupabaseStorageService();
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes("test-bytes"));

        var (ok, err) = await fake.UploadAsync("org1/file.jpg", ms, "image/jpeg");
        Assert.True(ok);
        Assert.Null(err);

        var url = await fake.CreateSignedUrlAsync("org1/file.jpg");
        Assert.NotNull(url);

        Assert.True(await fake.DeleteBatchAsync(["org1/file.jpg"]));
        Assert.Null(await fake.CreateSignedUrlAsync("org1/file.jpg"));
    }

    [Fact]
    public void SerializableRetryHelper_DetectsNonSerializationAsFalse()
    {
        Assert.False(SerializableRetryHelper.IsSerializationFailure(new InvalidOperationException("nope")));
    }

    [Fact]
    public async Task GenerateJwt_PreservesSubOrgIdAndRoleClaimsUnderJsonWebTokenHandler()
    {
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Issuer"] = "SRAAS.Api",
                ["Jwt:Audience"] = "SRAAS.Client",
                ["Jwt:Secret"] = "IntegrationTestSuperSecretKeyMinimum32Chars!!"
            })
            .Build();

        var auth = new AuthService(null!, new PasswordService(), null!, config);
        var member = new SRAAS.Api.Entities.OrgMember
        {
            Id = Guid.NewGuid(),
            OrgId = Guid.NewGuid(),
            Role = SRAAS.Api.Enums.MemberRoleEnum.Admin,
            Email = "admin@test.com",
            Name = "Admin"
        };

        var jwt = auth.GenerateJwt(member);
        var handler = new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler { MapInboundClaims = false };
        var result = await handler.ValidateTokenAsync(jwt, new Microsoft.IdentityModel.Tokens.TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = "SRAAS.Api",
            ValidAudience = "SRAAS.Client",
            IssuerSigningKey = new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(
                Encoding.UTF8.GetBytes("IntegrationTestSuperSecretKeyMinimum32Chars!!")),
            NameClaimType = "sub",
            RoleClaimType = "role",
            ClockSkew = TimeSpan.Zero
        });

        Assert.True(result.IsValid);
        Assert.Equal("admin", result.ClaimsIdentity.FindFirst("role")?.Value);
        Assert.Equal(member.Id.ToString(), result.ClaimsIdentity.FindFirst("sub")?.Value);
        Assert.Equal(member.OrgId.ToString(), result.ClaimsIdentity.FindFirst("org_id")?.Value);
    }

    [Fact]
    public void DbContext_CreateScript_MapsPostgresEnumsInPublicSchemaWithoutDuplicateSchema()
    {
        var options = new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<SRAAS.Api.Data.SraasDbContext>()
            .UseNpgsql("Host=localhost;Database=dummy;Username=postgres;Password=postgres", npgsql =>
            {
                npgsql.MapEnum<SRAAS.Api.Enums.AppTypeEnum>("app_type_enum");
                npgsql.MapEnum<SRAAS.Api.Enums.MemberRoleEnum>("member_role_enum");
                npgsql.MapEnum<SRAAS.Api.Enums.MemberStatusEnum>("member_status_enum");
                npgsql.MapEnum<SRAAS.Api.Enums.InviteTypeEnum>("invite_type_enum");
                npgsql.MapEnum<SRAAS.Api.Enums.ChannelTypeEnum>("channel_type_enum");
                npgsql.MapEnum<SRAAS.Api.Enums.ContentTypeEnum>("content_type_enum");
            })
            .Options;

        using var db = new SRAAS.Api.Data.SraasDbContext(options);
        var script = Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.GenerateCreateScript(db.Database);

        var createTypeLines = script.Split('\n')
            .Where(l => l.Contains("CREATE TYPE", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.Equal(6, createTypeLines.Count);
        Assert.DoesNotContain("CREATE SCHEMA", script);
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Fact]
    public void CorrelationIdMiddleware_AcceptsSafeIdAndRejectsHeaderInjection()
    {
        Assert.Equal("req-123_abc.1", SRAAS.Api.Middleware.CorrelationIdMiddleware.ResolveCorrelationId("req-123_abc.1"));

        var generatedForNull = SRAAS.Api.Middleware.CorrelationIdMiddleware.ResolveCorrelationId(null);
        Assert.Equal(32, generatedForNull.Length);

        var generatedForUnsafe = SRAAS.Api.Middleware.CorrelationIdMiddleware.ResolveCorrelationId("bad\r\nX-Injected: 1");
        Assert.NotEqual("bad\r\nX-Injected: 1", generatedForUnsafe);
        Assert.Equal(32, generatedForUnsafe.Length);
    }

    [Fact]
    public async Task GlobalExceptionHandler_ReturnsSanitizedProblemDetailsWithCorrelationId()
    {
        var captured = new List<Microsoft.AspNetCore.Mvc.ProblemDetails>();
        var problemSvc = new StubProblemDetailsService(captured);
        var handler = new SRAAS.Api.Middleware.GlobalExceptionHandler(
            problemSvc,
            new StubHostEnvironment { EnvironmentName = "Production" },
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SRAAS.Api.Middleware.GlobalExceptionHandler>.Instance);

        var httpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        httpContext.TraceIdentifier = "corr-test-999";
        httpContext.Request.Method = "GET";
        httpContext.Request.Path = "/api/crash";

        var handled = await handler.TryHandleAsync(
            httpContext,
            new InvalidOperationException("Sensitive DB connection detail"),
            CancellationToken.None);

        Assert.True(handled);
        Assert.Equal(500, httpContext.Response.StatusCode);
        var problem = Assert.Single(captured);
        Assert.Equal(500, problem.Status);
        Assert.Null(problem.Detail);
        Assert.Equal("corr-test-999", problem.Extensions["correlationId"]);
    }

    private sealed class StubProblemDetailsService(List<Microsoft.AspNetCore.Mvc.ProblemDetails> sink)
        : Microsoft.AspNetCore.Http.IProblemDetailsService
    {
        public ValueTask WriteAsync(Microsoft.AspNetCore.Http.ProblemDetailsContext context)
        {
            sink.Add(context.ProblemDetails);
            return ValueTask.CompletedTask;
        }

        public ValueTask<bool> TryWriteAsync(Microsoft.AspNetCore.Http.ProblemDetailsContext context)
        {
            sink.Add(context.ProblemDetails);
            return ValueTask.FromResult(true);
        }
    }

    private sealed class StubHostEnvironment : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "SRAAS.Api";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }
}
