using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace QuotationApi.Data;

/// <summary>The same tables on SQLite (the one-laptop version). It has its own migrations because migrations are specific to a database engine.</summary>
public class AppDbContextSqlite : AppDbContext
{
    public AppDbContextSqlite(DbContextOptions<AppDbContextSqlite> options) : base(options) { }
}

public class SqliteDesignTimeFactory : IDesignTimeDbContextFactory<AppDbContextSqlite>
{
    public AppDbContextSqlite CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<AppDbContextSqlite>().UseSqlite("Data Source=design.db").Options);
}
