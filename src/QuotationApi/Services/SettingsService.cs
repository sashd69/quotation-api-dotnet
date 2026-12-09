using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using QuotationApi.Data;
using QuotationApi.Models;

namespace QuotationApi.Services;

/// <summary>Reads the admin-editable settings (cached for a short time so every request is not a database call).</summary>
public class SettingsService
{
    public const string TokenHours = "auth.tokenHours";
    public const string MinPasswordLength = "auth.minPasswordLength";
    public const string AllowSelfSignup = "auth.allowSelfSignup";
    public const string ItemsPerPerson = "support.itemsPerPerson";
    public const string SelfApproval = "quotes.selfApproval";
    public const string SalesCanEditCatalogue = "catalogue.salesCanEdit";

    /// <summary>Company and bank details printed on every quotation. Keys are "company.x" and "bank.x".</summary>
    public static readonly (string Field, string Key, string Label, string Default)[] CompanyFields =
    {
        ("name", "company.name", "Company name", "Shiva Analyticals (India) Private Limited"),
        ("addressLine1", "company.addressLine1", "Address line 1", "Plot No.24D (P) & 34D, KIADB Industrial Area,"),
        ("addressLine2", "company.addressLine2", "Address line 2", "Hoskote, Bangalore-562114, INDIA"),
        ("phone", "company.phone", "Phone", "+91-80-28015333"),
        ("email", "company.email", "E-mail", "seetepalli.rao@shivaanalyticals.com"),
        ("website", "company.website", "Website", "www.shivaanalyticals.com"),
        ("msme", "company.msme", "MSME registration number", "UDYAM-KR-02-0000566"),
        ("gst", "company.gst", "GST ID", "29AACCS8434K1ZV"),
        ("pan", "company.pan", "PAN number", "AACCS8434K"),
        ("hsn", "company.hsn", "HSN / SAC code", "998346"),
        ("state", "company.state", "State name and code", "Karnataka (KA)"),
        ("quoteNotes", "company.quoteNotes", "Notes printed after the TAT on every quotation", "Sample Preparation Charges are not applicable where the Customer submits pulp samples of 300g having a particle size of less than 75 µm. In the case of rock and rock chip samples, the Customer shall provide a sample quantity ranging from 1.0 kg to 2.0 kg, as may be required by the Laboratory, depending upon the particle size, homogeneity, and representativeness of the material.\n\nGST: 18% applicable on Invoice Value as per Govt. Rules, Sample Quantity: 300g in the case of pulp samples of <75 microns.\n\nPlease pack the samples suitably to ensure the integrity of the samples is maintained, avoiding intermixing of the samples due to mishandling during the transportation. May pack the samples in thick polythene covers sealed and further packed in thick cloth covers with indelible identification."),
        ("bankAccountName", "bank.accountName", "Account name", "Shiva Analyticals (India) Private Limited"),
        ("bankName", "bank.name", "Bank", "Kotak Mahindra Bank Ltd."),
        ("bankBranch", "bank.branch", "Branch", ""),
        ("bankAccountNumber", "bank.accountNumber", "Account number", "204044006280"),
        ("bankAccountType", "bank.accountType", "Account type", ""),
        ("bankIfsc", "bank.ifsc", "IFSC code", "KKBK0000422"),
        ("bankSwift", "bank.swift", "SWIFT / BIC code", "")
    };

    private const string CacheKey = "app-settings";
    private readonly AppDbContext _db;
    private readonly IMemoryCache _cache;

    public SettingsService(AppDbContext db, IMemoryCache cache) { _db = db; _cache = cache; }

    /// <summary>The settings created on first start, with the value, limits and meaning of each.</summary>
    public static IEnumerable<AppSetting> Defaults() => CompanyFields.Select(f => new AppSetting
    {
        Key = f.Key, Value = f.Default, Category = f.Key.StartsWith("bank.") ? "Bank" : "Company", DataType = "string", Description = f.Label
    }).Concat(new[]
    {
        new AppSetting { Key = TokenHours, Value = "8", Category = "Security", DataType = "number", Min = 1, Max = 72, Description = "How many hours a sign-in lasts" },
        new AppSetting { Key = MinPasswordLength, Value = "8", Category = "Security", DataType = "number", Min = 8, Max = 64, Description = "Shortest password allowed when creating an account" },
        new AppSetting { Key = AllowSelfSignup, Value = "true", Category = "Security", DataType = "boolean", Description = "Let people create their own Sales or Support account" },
        new AppSetting { Key = SelfApproval, Value = "false", Category = "Quotations", DataType = "boolean", Description = "Let sales staff approve or reject their own quotations (for a business run by one or two people)" },
        new AppSetting { Key = SalesCanEditCatalogue, Value = "false", Category = "Quotations", DataType = "boolean", Description = "Let sales staff change the test catalogue and the company and bank details (for a business run by one or two people)" },
        new AppSetting { Key = ItemsPerPerson, Value = "10", Category = "Operations", DataType = "number", Min = 1, Max = 100, Description = "Open quotes and complaints one person can handle at a time (used for the workload view)" }
    });

    private async Task<Dictionary<string, string>> Load() =>
        await _cache.GetOrCreateAsync(CacheKey, async e =>
        {
            e.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(30);
            return await _db.AppSettings.AsNoTracking().ToDictionaryAsync(s => s.Key, s => s.Value);
        }) ?? new();

    public async Task<int> GetInt(string key, int fallback) =>
        (await Load()).TryGetValue(key, out var v) && int.TryParse(v, out var n) ? n : fallback;

    public async Task<bool> GetBool(string key, bool fallback) =>
        (await Load()).TryGetValue(key, out var v) && bool.TryParse(v, out var b) ? b : fallback;

    public void Invalidate() => _cache.Remove(CacheKey);
}
