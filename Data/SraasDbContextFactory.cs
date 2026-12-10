using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using SRAAS.Api.Enums;

namespace SRAAS.Api.Data;

/// <summary>
/// Design-time factory for `dotnet ef migrations` commands without booting web middleware.
/// </summary>
public class SraasDbContextFactory : IDesignTimeDbContextFactory<SraasDbContext>
{
    public SraasDbContext CreateDbContext(string[] args)
    {
        var connStr = Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection")
                      ?? "Host=localhost;Port=5432;Database=sraas_design;Username=postgres;Password=postgres";

        var optionsBuilder = new DbContextOptionsBuilder<SraasDbContext>();
        optionsBuilder.UseNpgsql(connStr, npgsql =>
        {
            npgsql.MapEnum<AppTypeEnum>("app_type_enum");
            npgsql.MapEnum<MemberRoleEnum>("member_role_enum");
            npgsql.MapEnum<MemberStatusEnum>("member_status_enum");
            npgsql.MapEnum<InviteTypeEnum>("invite_type_enum");
            npgsql.MapEnum<ChannelTypeEnum>("channel_type_enum");
            npgsql.MapEnum<ContentTypeEnum>("content_type_enum");
        });

        return new SraasDbContext(optionsBuilder.Options);
    }
}
