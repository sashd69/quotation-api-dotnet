using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace QuotationApi.Data;

/// <summary>Lets "dotnet ef migrations add" build the PostgreSQL schema without a running database.</summary>
public class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args)
    {
        var cs = Environment.GetEnvironmentVariable("ConnectionStrings__Default");
        if (cs is null || DbProvider.Detect(DbProvider.NormalizeConnectionString(cs)) != DbKind.Postgres)
            cs = "Host=localhost;Database=design;Username=design;Password=design";
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(DbProvider.NormalizeConnectionString(cs)).Options;
        return new AppDbContext(options);
    }
}
