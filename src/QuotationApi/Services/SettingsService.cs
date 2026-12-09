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

    private const string CacheKey = "app-settings";
    private readonly AppDbContext _db;
    private readonly IMemoryCache _cache;

    public SettingsService(AppDbContext db, IMemoryCache cache) { _db = db; _cache = cache; }

    /// <summary>The settings created on first start, with the value, limits and meaning of each.</summary>
    public static IEnumerable<AppSetting> Defaults() => new[]
    {
        new AppSetting { Key = TokenHours, Value = "8", Category = "Security", DataType = "number", Min = 1, Max = 72, Description = "How many hours a sign-in lasts" },
        new AppSetting { Key = MinPasswordLength, Value = "8", Category = "Security", DataType = "number", Min = 8, Max = 64, Description = "Shortest password allowed when creating an account" },
        new AppSetting { Key = AllowSelfSignup, Value = "true", Category = "Security", DataType = "boolean", Description = "Let people create their own Sales or Support account" },
        new AppSetting { Key = SelfApproval, Value = "false", Category = "Quotations", DataType = "boolean", Description = "Let sales staff approve or reject their own quotations (for a business run by one or two people)" },
        new AppSetting { Key = SalesCanEditCatalogue, Value = "false", Category = "Quotations", DataType = "boolean", Description = "Let sales staff add, change and delete tests in the test catalogue (for a business run by one or two people)" },
        new AppSetting { Key = ItemsPerPerson, Value = "10", Category = "Operations", DataType = "number", Min = 1, Max = 100, Description = "Open quotes and complaints one person can handle at a time (used for the workload view)" }
    };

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
