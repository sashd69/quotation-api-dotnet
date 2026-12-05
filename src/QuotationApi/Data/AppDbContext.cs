using Microsoft.EntityFrameworkCore;
using QuotationApi.Models;

namespace QuotationApi.Data;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<Quotation> Quotations => Set<Quotation>();
    public DbSet<QuotationItem> Items => Set<QuotationItem>();
    public DbSet<ContactLog> ContactLogs => Set<ContactLog>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Quotation>().HasMany(q => q.Items).WithOne().HasForeignKey(i => i.QuotationId);
        b.Entity<Quotation>().HasMany(q => q.ContactLogs).WithOne().HasForeignKey(c => c.QuotationId);
        foreach (var p in new[] { "Subtotal", "Cgst", "Sgst", "Igst", "Total" })
            b.Entity<Quotation>().Property(p).HasPrecision(18, 2);
        b.Entity<QuotationItem>().Property(i => i.UnitPrice).HasPrecision(18, 2);
        b.Entity<QuotationItem>().Property(i => i.GstRate).HasPrecision(5, 2);
    }
}
