using QuotationApi.Models;
using QuotationApi.Services;

namespace QuotationApi.Data;

/// <summary>Starting data: departments, settings, the test catalogue and (only when allowed) the first accounts.</summary>
public static class SeedData
{
    public static void Run(AppDbContext db, IConfiguration config, bool development, bool desktop, string dataFolder, ILogger logger)
    {
        if (!db.Departments.Any())
        {
            db.Departments.AddRange(PortalEndpoints.DefaultDepartments.Select(n => new Department { Name = n }));
            db.SaveChanges();
        }

        var existing = db.AppSettings.Select(s => s.Key).ToHashSet();
        var missing = SettingsService.Defaults().Where(s => !existing.Contains(s.Key)).ToList();
        // A business run by one person: they approve their own quotations
        if (config.GetValue("Seed:SelfApproval", desktop))
            foreach (var s in missing.Where(s => s.Key == SettingsService.SelfApproval || s.Key == SettingsService.SalesCanEditCatalogue)) s.Value = "true";
        if (missing.Count > 0) { db.AppSettings.AddRange(missing); db.SaveChanges(); }

        // The one-laptop version starts with an empty catalogue: the owner types or imports their own tests.
        // The sample tests are removed from any copy that already has them (ids are fixed, so real tests are never touched).
        if (desktop)
        {
            var samples = db.LabTests.Where(t => t.Id.StartsWith("550e8400-e29b-41d4-a716-4466554400")).ToList();
            if (samples.Count > 0) { db.LabTests.RemoveRange(samples); db.SaveChanges(); }
        }
        // Sample tests are added once, on first start only, so deleting them all later does not bring them back
        else if (!db.AppSettings.Any(s => s.Key == "internal.sampleTestsAdded"))
        {
            db.AppSettings.Add(new AppSetting { Key = "internal.sampleTestsAdded", Value = "true", Category = "Internal", DataType = "string", Description = "Marker" });
            db.SaveChanges();
            using var stream = db.LabTests.Any() ? null : typeof(SeedData).Assembly.GetManifestResourceStream("lab-tests.json");
            if (stream is not null)
            {
                using var reader = new StreamReader(stream);
                foreach (var t in System.Text.Json.Nodes.JsonNode.Parse(reader.ReadToEnd())!.AsArray())
                    db.LabTests.Add(new LabTest
                    {
                        Id = t!["id"]!.GetValue<string>(), Name = t["name"]!.GetValue<string>(),
                        Category = t["category"]!.GetValue<string>(), IsActive = t["isActive"]?.GetValue<bool>() ?? true,
                        Json = t.ToJsonString()
                    });
                db.SaveChanges();
            }
        }

        // Tests saved before turnaround became free text carry only a number of days: show it as typed, with the unit
        foreach (var t in db.LabTests.ToList())
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(t.Json)!.AsObject();
            if (node.ContainsKey("tat")) continue;
            var days = node["turnaroundTime"]?.GetValue<decimal>() ?? 0;
            node["tat"] = days > 0 ? $"{days:0.##} working days" : "";
            t.Json = node.ToJsonString();
        }
        db.SaveChanges();

        if (db.Users.Any()) return;

        if (desktop)
        {
            // The owner creates their own account in the browser on first use. This extra administrator is only
            // for emergencies (forgotten password); its password is written once to a file in the Data folder.
            var recoveryPassword = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(12)).Replace('/', 'x').Replace('+', 'y').TrimEnd('=');
            db.Users.Add(new AppUser
            {
                Email = "admin@local", FirstName = "Recovery", LastName = "Administrator", Role = "admin",
                PasswordHash = PasswordHasher.Hash(recoveryPassword)
            });
            db.SaveChanges();
            File.WriteAllLines(Path.Combine(dataFolder, "admin-recovery.txt"), new[]
            {
                "Emergency administrator login (use only if you forget your own password)",
                "",
                "Email:    admin@local",
                $"Password: {recoveryPassword}",
                "",
                "Keep this file private."
            });
            return;
        }

        // Demo accounts (password123) only while developing, or when explicitly switched on for a public demo.
        if (config.GetValue("Seed:DemoUsers", development))
        {
            AppUser U(string email, string first, string last, string role, string dept, string deptId) => new()
            {
                Email = email, FirstName = first, LastName = last, Role = role, Department = dept, DepartmentId = deptId,
                PasswordHash = PasswordHasher.Hash("password123")
            };
            db.Users.AddRange(
                U("admin@shivaanalyticals.com", "Admin", "User", "admin", "Food and agriculture", "1"),
                U("sales@shivaanalyticals.com", "Sales", "Representative", "sales", "Ores and minerals", "2"),
                U("support@shivaanalyticals.com", "Support", "Specialist", "support", "Environmental", "4"),
                U("management@shivaanalyticals.com", "Management", "Director", "management", "Pharmaceutical", "5"));
            db.SaveChanges();
            logger.LogWarning("Demo accounts were created with a well-known password. Do not use this on a real deployment.");
            return;
        }

        // Real deployment: create the first administrator from configuration so someone can sign in.
        var adminEmail = config["Seed:AdminEmail"]?.Trim().ToLowerInvariant();
        var adminPassword = config["Seed:AdminPassword"];
        if (string.IsNullOrEmpty(adminEmail) || string.IsNullOrEmpty(adminPassword))
        {
            logger.LogWarning("No users exist and Seed:AdminEmail / Seed:AdminPassword are not set, so nobody can sign in yet.");
            return;
        }
        if (adminPassword.Length < 12) throw new InvalidOperationException("Seed:AdminPassword must be at least 12 characters.");
        db.Users.Add(new AppUser
        {
            Email = adminEmail, FirstName = "System", LastName = "Administrator", Role = "admin",
            PasswordHash = PasswordHasher.Hash(adminPassword)
        });
        db.SaveChanges();
        logger.LogInformation("First administrator {Email} created.", adminEmail);
    }
}
