using Microsoft.EntityFrameworkCore;
using QuotationApi.Data;

namespace QuotationApi.Services;

/// <summary>One-laptop version: keeps a dated copy of the database (one per day, the last 30 are kept).</summary>
public class BackupService : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly string _folder;
    private readonly ILogger<BackupService> _log;

    public BackupService(IServiceScopeFactory scopes, string folder, ILogger<BackupService> log)
    {
        _scopes = scopes; _folder = folder; _log = log;
    }

    public static string FileFor(string folder, DateTime day) => Path.Combine(folder, $"quotations-{day:yyyy-MM-dd}.db");

    /// <summary>Writes today's backup if it does not exist yet. Returns the file, or null if one was already there.</summary>
    public static async Task<string?> RunOnce(AppDbContext db, string folder, DateTime now)
    {
        Directory.CreateDirectory(folder);
        var target = FileFor(folder, now);
        if (File.Exists(target)) return null;
        var temp = target + ".tmp";
        if (File.Exists(temp)) File.Delete(temp);
        // VACUUM INTO writes a complete, consistent copy even while the app is running
        await db.Database.ExecuteSqlRawAsync($"VACUUM INTO '{temp.Replace("'", "''")}'");
        File.Move(temp, target);
        foreach (var old in Directory.GetFiles(folder, "quotations-*.db").OrderByDescending(f => f).Skip(30))
            File.Delete(old);
        return target;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopes.CreateScope();
                var made = await RunOnce(scope.ServiceProvider.GetRequiredService<AppDbContext>(), _folder, DateTime.Now);
                if (made is not null) _log.LogInformation("Backup written to {File}", made);
            }
            catch (Exception ex) { _log.LogError(ex, "Backup failed"); }
            await Task.Delay(TimeSpan.FromHours(3), stoppingToken).ContinueWith(_ => { });
        }
    }
}
