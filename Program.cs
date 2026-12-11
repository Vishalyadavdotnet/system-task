using AspNetCoreRateLimit;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Scalar.AspNetCore;
using Serilog;
using Serilog.Events;
using Serilog.Formatting.Compact;
using SRAAS.Api.Data;
using SRAAS.Api.Enums;
using SRAAS.Api.Middleware;
using SRAAS.Api.Services;
using System.Text;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((context, services, loggerConfiguration) =>
    loggerConfiguration
        .ReadFrom.Configuration(context.Configuration)
        .ReadFrom.Services(services)
        .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
        .MinimumLevel.Override("Microsoft.EntityFrameworkCore", LogEventLevel.Warning)
        .Enrich.FromLogContext()
        .Enrich.WithProperty("Application", "SRAAS.Api")
        .WriteTo.Console(new RenderedCompactJsonFormatter()));

// ═══════════════════════════════════════════════════
//  DATABASE
// ═══════════════════════════════════════════════════
// Resolve connection string & cert via IServiceProvider so test hosts / deferred configuration overrides apply cleanly.
builder.Services.AddDbContext<SraasDbContext>((sp, options) =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    var env = sp.GetRequiredService<IWebHostEnvironment>();
    var rawConnStr = config.GetConnectionString("DefaultConnection");
    if (!string.IsNullOrWhiteSpace(rawConnStr))
    {
        var csb = new Npgsql.NpgsqlConnectionStringBuilder(rawConnStr);
        var configuredCert = config["Database:RootCertificatePath"];
        var defaultCert = Path.Combine(AppContext.BaseDirectory, "Certificates", "prod-ca-2021.crt");
        var certPath = !string.IsNullOrWhiteSpace(configuredCert) ? configuredCert : defaultCert;
        if (!env.IsEnvironment("Testing")
            && File.Exists(certPath)
            && csb.SslMode != Npgsql.SslMode.Disable
            && !string.Equals(csb.Host, "localhost", StringComparison.OrdinalIgnoreCase)
            && csb.Host != "127.0.0.1")
        {
            csb.RootCertificate = certPath;
            csb.SslMode = Npgsql.SslMode.VerifyFull;
            rawConnStr = csb.ConnectionString;
        }
    }

    options.UseNpgsql(
        rawConnStr,
        npgsql =>
        {
            npgsql.MapEnum<AppTypeEnum>("app_type_enum");
            npgsql.MapEnum<MemberRoleEnum>("member_role_enum");
            npgsql.MapEnum<MemberStatusEnum>("member_status_enum");
            npgsql.MapEnum<InviteTypeEnum>("invite_type_enum");
            npgsql.MapEnum<ChannelTypeEnum>("channel_type_enum");
            npgsql.MapEnum<ContentTypeEnum>("content_type_enum");
        });
});

// ═══════════════════════════════════════════════════
//  JWT AUTHENTICATION
// ═══════════════════════════════════════════════════
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer();

builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
    .Configure<IConfiguration>((options, config) =>
    {
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer           = true,
            ValidateAudience         = true,
            ValidateLifetime         = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer              = config["Jwt:Issuer"],
            ValidAudience            = config["Jwt:Audience"],
            IssuerSigningKey         = new SymmetricSecurityKey(
                Encoding.UTF8.GetBytes(config["Jwt:Secret"]!)),
            NameClaimType            = "sub",
            RoleClaimType            = "role",
            ClockSkew                = TimeSpan.Zero
        };
    });

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("AdminOnly", policy => policy.RequireRole("admin"));
});

// ═══════════════════════════════════════════════════
//  RATE LIMITING
// ═══════════════════════════════════════════════════
builder.Services.AddMemoryCache();
builder.Services.Configure<IpRateLimitOptions>(options =>
{
    options.EnableEndpointRateLimiting = true;
    options.StackBlockedRequests       = false;
    options.RealIpHeader               = "";
    options.ClientIdHeader             = "";
    options.GeneralRules               = new List<RateLimitRule>
    {
        new() { Endpoint = "POST:/api/auth/login",              Period = "5m",  Limit = 10  },
        new() { Endpoint = "POST:/api/orgs/register",           Period = "10m", Limit = 3   },
        new() { Endpoint = "POST:/api/invites/join",            Period = "10m", Limit = 5   },
        new() { Endpoint = "POST:/api/messages",                Period = "1m",  Limit = 60  },
        new() { Endpoint = "POST:/api/files/upload",            Period = "1m",  Limit = 10  },
        new() { Endpoint = "POST:/api/webhooks/whatsapp/sync",  Period = "1m",  Limit = 120 },
        new() { Endpoint = "POST:/api/webhooks/whatsapp/media", Period = "1m",  Limit = 60  },
        new() { Endpoint = "GET:/api/app/latest.apk",           Period = "1m",  Limit = 10  }
    };
});
builder.Services.AddInMemoryRateLimiting();
builder.Services.AddSingleton<IRateLimitConfiguration, RateLimitConfiguration>();

// ═══════════════════════════════════════════════════
//  SERVICES
// ═══════════════════════════════════════════════════
builder.Services.AddHttpClient("SupabaseStorage");
builder.Services.AddScoped<ISupabaseStorageService, SupabaseStorageService>();
builder.Services.AddScoped<IStorageRetentionService, StorageRetentionService>();
builder.Services.AddScoped<IPasswordService, PasswordService>();
builder.Services.AddScoped<IAuditService, AuditService>();
builder.Services.AddScoped<IAuthService, AuthService>();
builder.Services.AddScoped<IChannelAccessService, ChannelAccessService>();
builder.Services.AddScoped<IWhatsAppSyncService, WhatsAppSyncService>();
builder.Services.AddHostedService<RefreshTokenCleanupService>();

// ═══════════════════════════════════════════════════
//  OPENAPI (.NET 10 built-in) + Scalar
// ═══════════════════════════════════════════════════
builder.Services.AddOpenApi("v1");
builder.Services.AddHealthChecks();
builder.Services.AddProblemDetails(options =>
{
    options.CustomizeProblemDetails = ctx =>
    {
        ctx.ProblemDetails.Extensions["correlationId"] = ctx.HttpContext.TraceIdentifier;
    };
});
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();

// ═══════════════════════════════════════════════════
//  CONTROLLERS + JSON
// ═══════════════════════════════════════════════════
builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.PropertyNamingPolicy =
            System.Text.Json.JsonNamingPolicy.CamelCase;
        options.JsonSerializerOptions.DefaultIgnoreCondition =
            System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
    });

// ═══════════════════════════════════════════════════
//  CORS
// ═══════════════════════════════════════════════════
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowFrontend", policy =>
    {
        policy.WithOrigins(
                builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
                ?? ["http://localhost:3000", "http://localhost:5173"])
              .AllowAnyHeader()
              .AllowAnyMethod()
              .WithExposedHeaders(
                  "X-Page",
                  "X-Page-Size",
                  "X-Total-Count",
                  "X-Total-Pages",
                  "X-Has-More",
                  "X-Next-Cursor",
                  "X-Correlation-Id");
    });
});

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = 1;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});

var app = builder.Build();

// Explicit migration runner for deploy pipelines (`dotnet SRAAS.Api.dll --migrate`)
if (args.Contains("--migrate"))
{
    using var migrationScope = app.Services.CreateScope();
    var db = migrationScope.ServiceProvider.GetRequiredService<SraasDbContext>();
    await db.Database.MigrateAsync();
    return;
}

// ═══════════════════════════════════════════════════
//  MIDDLEWARE PIPELINE
// ═══════════════════════════════════════════════════

if (app.Environment.IsDevelopment())
{
    // OpenAPI JSON & Scalar UI only exposed in Development
    app.MapOpenApi();
    app.MapScalarApiReference(options =>
    {
        options.Title             = "SRAAS API Explorer";
        options.Theme             = ScalarTheme.DeepSpace;
        options.DefaultHttpClient = new(ScalarTarget.CSharp, ScalarClient.HttpClient);
        options.ShowSidebar = true;
        options.HideModels  = false;
        options.DarkMode    = true;
        options.AddPreferredSecuritySchemes("Bearer");
    });
}
else
{
    app.UseHsts();
}

app.UseForwardedHeaders();
app.UseMiddleware<CorrelationIdMiddleware>();
app.UseExceptionHandler();
app.UseSerilogRequestLogging();
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    context.Response.Headers["X-Permitted-Cross-Domain-Policies"] = "none";
    await next();
});
app.UseHttpsRedirection();
app.UseIpRateLimiting();
app.UseCors("AllowFrontend");
app.UseAuthentication();
app.UseAuthorization();
app.MapHealthChecks("/health");
app.MapGet("/health/db", async (SraasDbContext db, CancellationToken ct) =>
{
    try
    {
        await db.Database.ExecuteSqlRawAsync("SELECT 1", ct);
        return Results.Ok(new { status = "ok", database = "connected", utc = DateTime.UtcNow });
    }
    catch (Exception ex)
    {
        return Results.Json(
            new { status = "error", database = "disconnected", error = ex.GetType().Name },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
});
app.MapControllers();

app.Run();

public partial class Program { }
