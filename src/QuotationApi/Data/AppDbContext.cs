using Microsoft.EntityFrameworkCore;
using QuotationApi.Models;

namespace QuotationApi.Data;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }
    protected AppDbContext(DbContextOptions options) : base(options) { }

    public DbSet<Quotation> Quotations => Set<Quotation>();
    public DbSet<QuotationItem> Items => Set<QuotationItem>();
    public DbSet<ContactLog> ContactLogs => Set<ContactLog>();
    public DbSet<AppUser> Users => Set<AppUser>();
    public DbSet<PortalContact> PortalContacts => Set<PortalContact>();
    public DbSet<PortalQuote> PortalQuotes => Set<PortalQuote>();
    public DbSet<LabTest> LabTests => Set<LabTest>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<Department> Departments => Set<Department>();
    public DbSet<AppSetting> AppSettings => Set<AppSetting>();
    public DbSet<PortalComplaint> PortalComplaints => Set<PortalComplaint>();
    public DbSet<PortalSample> PortalSamples => Set<PortalSample>();
    public DbSet<SalesTargetRow> SalesTargets => Set<SalesTargetRow>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Quotation>().HasMany(q => q.Items).WithOne().HasForeignKey(i => i.QuotationId);
        b.Entity<Quotation>().HasMany(q => q.ContactLogs).WithOne().HasForeignKey(c => c.QuotationId);
        foreach (var p in new[] { "Subtotal", "Cgst", "Sgst", "Igst", "Total" })
            b.Entity<Quotation>().Property(p).HasPrecision(18, 2);
        b.Entity<QuotationItem>().Property(i => i.UnitPrice).HasPrecision(18, 2);
        b.Entity<QuotationItem>().Property(i => i.GstRate).HasPrecision(5, 2);

        b.Entity<AppUser>().HasIndex(u => u.Email).IsUnique();
        b.Entity<PortalContact>().HasKey(c => c.Id);
        b.Entity<PortalContact>().HasIndex(c => c.OwnerEmail);
        b.Entity<PortalContact>().HasIndex(c => c.Department);
        b.Entity<PortalQuote>().HasKey(q => q.Id);
        b.Entity<PortalQuote>().HasIndex(q => q.OwnerEmail);
        b.Entity<PortalQuote>().HasIndex(q => q.Department);
        b.Entity<PortalQuote>().Property(q => q.FinalAmount).HasPrecision(18, 2);
        b.Entity<LabTest>().HasKey(t => t.Id);
        b.Entity<AuditLog>().HasIndex(a => a.At);
        b.Entity<Department>().HasIndex(d => d.Name).IsUnique();
        b.Entity<Department>().Property(d => d.Budget).HasPrecision(18, 2);
        b.Entity<AppSetting>().HasKey(s => s.Key);
        b.Entity<PortalComplaint>().HasKey(c => c.Id);
        b.Entity<PortalComplaint>().HasIndex(c => c.Status);
        b.Entity<PortalSample>().HasKey(s => s.Id);
        b.Entity<SalesTargetRow>().HasIndex(t => new { t.EmployeeEmail, t.Year }).IsUnique();
        b.Entity<SalesTargetRow>().Property(t => t.AnnualTarget).HasPrecision(18, 2);
        b.Entity<PortalSample>().HasIndex(s => s.QuoteId);
    }
}
