using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using QuotationApi.Data;
using QuotationApi.Models;
using QuotationApi.Services;

namespace QuotationApi;

/// <summary>REST endpoints used by the React sales portal. The server owns ids, timestamps, totals and statistics.</summary>
public static class PortalEndpoints
{
    public static readonly string[] DefaultDepartments =
        { "Food and agriculture", "Ores and minerals", "Materials", "Environmental", "Pharmaceutical" };

    /// <summary>Departments that can receive new work, in the order they were created.</summary>
    static async Task<List<string>> ActiveDepartments(AppDbContext db) =>
        await db.Departments.AsNoTracking().Where(d => d.IsActive).OrderBy(d => d.Id).Select(d => d.Name).ToListAsync();

    /// <summary>Every department, including switched-off ones that still have history.</summary>
    static async Task<List<string>> AllDepartments(AppDbContext db) =>
        await db.Departments.AsNoTracking().OrderBy(d => d.Id).Select(d => d.Name).ToListAsync();

    static readonly string[] ProgressStatuses =
        { "initial_call", "offline_meeting", "quotation_phase", "negotiation", "closed_won", "closed_lost" };
    static readonly string[] Priorities = { "low", "medium", "high" };
    static readonly string[] QuoteStatuses = { "draft", "pending", "approved", "rejected", "completed", "revised" };
    // Approving or rejecting a quotation is a management decision, not something its author can do.
    static readonly string[] SalesQuoteStatuses = { "draft", "pending", "revised", "completed" };
    static readonly string[] SelfApprovalStatuses = { "draft", "pending", "revised", "completed", "approved", "rejected" };

    // ---- helpers ----
    public static string EmailOf(ClaimsPrincipal u) => u.Identity!.Name!;
    public static string RoleOf(ClaimsPrincipal u) => (u.FindFirstValue(ClaimTypes.Role) ?? "").ToLowerInvariant();
    static string UserId(ClaimsPrincipal u) => u.FindFirstValue(ClaimTypes.NameIdentifier) ?? "";
    static string FullName(ClaimsPrincipal u) => $"{u.FindFirstValue(ClaimTypes.GivenName)} {u.FindFirstValue(ClaimTypes.Surname)}".Trim();

    static string? Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    static decimal Num(JsonObject o, string key)
    {
        if (o[key] is JsonValue v)
        {
            if (v.TryGetValue<decimal>(out var d)) return d;
            if (v.TryGetValue<double>(out var f)) return (decimal)f;
        }
        return 0m;
    }
    static string Cut(string? s, int max) => string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s[..max];
    /// <summary>Times are stored as UTC; always send them with a trailing Z so browsers show the right local time.
    static string Iso(DateTime t) => DateTime.SpecifyKind(t, DateTimeKind.Utc).ToString("o", CultureInfo.InvariantCulture);
    static IResult Bad(string message) => Results.BadRequest(new { error = message });
    static IResult Json(IEnumerable<string> rows) => Results.Content("[" + string.Join(",", rows) + "]", "application/json");

    public static void Audit(AppDbContext db, string email, string action, string module, string details, bool ok = true) =>
        db.AuditLogs.Add(new AuditLog { UserEmail = email, Action = action, Module = module, Details = Cut(details, 500), Success = ok });

    public static void Map(WebApplication app)
    {
        MapContacts(app);
        MapQuotes(app);
        MapReference(app);
        MapMetrics(app);
        MapSupport(app);
        MapManagement(app);
        MapAdmin(app);
        MapTargets(app);
        MapCompany(app);
    }

    // ---------------------------------------------------------------- contacts
    static string? ValidateContact(JsonObject b)
    {
        if (string.IsNullOrWhiteSpace(Str(b, "customerName"))) return "Customer name is required.";
        if (string.IsNullOrWhiteSpace(Str(b, "companyName"))) return "Company name is required.";
        if (string.IsNullOrWhiteSpace(Str(b, "contactPerson"))) return "Contact person is required.";
        var email = Str(b, "email");
        if (!string.IsNullOrWhiteSpace(email) && !System.Net.Mail.MailAddress.TryCreate(email, out _)) return "Enter a valid email address.";
        if (!ProgressStatuses.Contains(Str(b, "progressStatus") ?? "")) return "Choose a valid progress status.";
        if (!Priorities.Contains(Str(b, "priority") ?? "medium")) return "Choose a valid priority.";
        return null;
    }

    static void MapContacts(WebApplication app)
    {
        var g = app.MapGroup("/api/contacts").RequireAuthorization();

        g.MapGet("/", async (ClaimsPrincipal u, AppDbContext db, string? department) =>
        {
            var q = db.PortalContacts.AsNoTracking().AsQueryable();
            if (RoleOf(u) == "sales") { var me = EmailOf(u); q = q.Where(c => c.OwnerEmail == me); }
            if (!string.IsNullOrWhiteSpace(department)) q = q.Where(c => c.Department == department);
            return Json(await q.OrderByDescending(c => c.CreatedAt).Select(c => c.Json).ToListAsync());
        });

        g.MapPost("/", async (JsonObject body, ClaimsPrincipal u, AppDbContext db) =>
        {
            if (ValidateContact(body) is { } err) return Bad(err);
            var dept = Str(body, "department") ?? "";
            if (!(await ActiveDepartments(db)).Contains(dept)) return Bad("Choose an active department first.");

            var now = DateTime.UtcNow;
            var status = Str(body, "progressStatus")!;
            body["id"] = "contact-" + Guid.NewGuid().ToString("N")[..12];
            body["salesEmployeeId"] = UserId(u);
            body["department"] = dept;
            body["priority"] = Str(body, "priority") ?? "medium";
            body["createdAt"] = Iso(now);
            body["updatedAt"] = Iso(now);
            body["statusHistory"] = new JsonArray(new JsonObject
            {
                ["id"] = "status-" + Guid.NewGuid().ToString("N")[..10],
                ["fromStatus"] = null,
                ["toStatus"] = status,
                ["timestamp"] = Iso(now),
                ["notes"] = "Initial contact created",
                ["changedBy"] = FullName(u)
            });

            var row = new PortalContact
            {
                Id = Str(body, "id")!, OwnerEmail = EmailOf(u), Department = dept,
                CustomerName = Cut(Str(body, "customerName"), 200), Company = Cut(Str(body, "companyName"), 200),
                Status = status, Priority = Str(body, "priority")!, CreatedAt = now, UpdatedAt = now, Json = body.ToJsonString()
            };
            db.PortalContacts.Add(row);
            Audit(db, row.OwnerEmail, "Contact created", "Sales", row.CustomerName);
            await db.SaveChangesAsync();
            return Results.Content(row.Json, "application/json", statusCode: 201);
        }).RequireAuthorization(p => p.RequireRole("Sales"));

        g.MapPut("/{id}", async (string id, JsonObject body, ClaimsPrincipal u, AppDbContext db) =>
        {
            var row = await db.PortalContacts.FindAsync(id);
            if (row is null) return Results.NotFound();
            if (row.OwnerEmail != EmailOf(u)) return Results.StatusCode(403);
            if (ValidateContact(body) is { } err) return Bad(err);

            var old = JsonNode.Parse(row.Json)!.AsObject();
            var now = DateTime.UtcNow;
            var newStatus = Str(body, "progressStatus")!;
            var history = (old["statusHistory"] as JsonArray)?.DeepClone() as JsonArray ?? new JsonArray();
            if (newStatus != row.Status)
                history.Add(new JsonObject
                {
                    ["id"] = "status-" + Guid.NewGuid().ToString("N")[..10],
                    ["fromStatus"] = row.Status,
                    ["toStatus"] = newStatus,
                    ["timestamp"] = Iso(now),
                    ["notes"] = Str(body, "statusNotes") ?? "",
                    ["changedBy"] = FullName(u)
                });

            body["id"] = id;
            body["salesEmployeeId"] = old["salesEmployeeId"]?.DeepClone();
            body["department"] = row.Department;
            body["createdAt"] = old["createdAt"]?.DeepClone();
            body["updatedAt"] = Iso(now);
            body["statusHistory"] = history;

            row.CustomerName = Cut(Str(body, "customerName"), 200);
            row.Company = Cut(Str(body, "companyName"), 200);
            row.Status = newStatus;
            row.Priority = Str(body, "priority") ?? "medium";
            row.UpdatedAt = now;
            row.Json = body.ToJsonString();
            Audit(db, row.OwnerEmail, "Contact updated", "Sales", row.CustomerName);
            await db.SaveChangesAsync();
            return Results.Content(row.Json, "application/json");
        }).RequireAuthorization(p => p.RequireRole("Sales"));

        g.MapDelete("/{id}", async (string id, ClaimsPrincipal u, AppDbContext db) =>
        {
            var row = await db.PortalContacts.FindAsync(id);
            if (row is null) return Results.NotFound();
            if (row.OwnerEmail != EmailOf(u)) return Results.StatusCode(403);
            db.PortalContacts.Remove(row);
            Audit(db, row.OwnerEmail, "Contact deleted", "Sales", row.CustomerName);
            await db.SaveChangesAsync();
            return Results.NoContent();
        }).RequireAuthorization(p => p.RequireRole("Sales"));
    }

    // ---------------------------------------------------------------- quotations
    /// <summary>Checks the quote and recalculates every amount on the server so totals cannot be tampered with.</summary>
    static string? PrepareQuote(JsonObject b)
    {
        if (string.IsNullOrWhiteSpace(Str(b, "title"))) return "Quote title is required.";
        if (string.IsNullOrWhiteSpace(Str(b, "customerName"))) return "Customer name is required.";
        if (b["tests"] is not JsonArray tests || tests.Count == 0) return "Add at least one test.";
        var taxType = Str(b, "taxType");
        if (taxType is not ("CGST_SGST" or "IGST" or "LUT")) return "Choose a tax type.";

        // Discount is per test. A line without its own percentage pays the full price, except on older quotes that still
        // carry a quote-wide percentage. The percentage is kept for editing but never printed; the quote shows the discounted price.
        var quoteDiscount = Num(b, "discountPercent");
        if (quoteDiscount < 0 || quoteDiscount > 100) return "The discount must be between 0 and 100 percent.";
        b["discountPercent"] = quoteDiscount;

        decimal subtotal = 0;
        foreach (var node in tests)
        {
            if (node is not JsonObject t) return "Invalid test line.";
            var qty = Num(t, "quantity");
            var price = Num(t, "unitPrice");
            if (qty <= 0 || price < 0) return "Every test needs a quantity above zero and a valid price.";
            var discount = t["discountPercent"] is JsonValue dv && (dv.TryGetValue<decimal>(out _) || dv.TryGetValue<double>(out _)) ? Num(t, "discountPercent") : quoteDiscount;
            if (discount < 0 || discount > 100) return "A test's discount must be between 0 and 100 percent.";
            var discounted = Math.Round(price * (100 - discount) / 100, 2);
            var line = Math.Round(qty * discounted, 2);
            t["discountedPrice"] = discounted;
            t["totalPrice"] = line;
            subtotal += line;
        }
        // Turnaround, and the notes that follow it, are printed exactly as typed
        b["tat"] = Cut((Str(b, "tat") ?? "").Trim(), 500);
        b["notesAfterTat"] = Cut((Str(b, "notesAfterTat") ?? "").Trim(), 4000);
        var extra = Math.Max(0, Num(b, "additionalCharges"));
        var total = subtotal + extra;
        decimal cgst = 0, sgst = 0, igst = 0;
        if (taxType == "CGST_SGST") { cgst = Math.Round(total * 9 / 100, 2); sgst = Math.Round(total * 9 / 100, 2); }
        else if (taxType == "IGST") igst = Math.Round(total * 18 / 100, 2);   // LUT (export under letter of undertaking) carries no tax
        var withTax = total + cgst + sgst + igst;
        var final = Math.Round(withTax, 0, MidpointRounding.AwayFromZero);

        b["subtotal"] = subtotal;
        b["additionalCharges"] = extra;
        b["totalAmount"] = total;
        b["cgstRate"] = taxType == "CGST_SGST" ? 9 : 0;
        b["sgstRate"] = taxType == "CGST_SGST" ? 9 : 0;
        b["igstRate"] = taxType == "IGST" ? 18 : 0;
        b["cgstAmount"] = cgst;
        b["sgstAmount"] = sgst;
        b["igstAmount"] = igst;
        b["totalTaxAmount"] = cgst + sgst + igst;
        b["roundOff"] = final - withTax;
        b["finalAmount"] = final;
        b["amountInWords"] = RupeesInWords(final);
        return null;
    }

    static readonly string[] Ones = { "", "One", "Two", "Three", "Four", "Five", "Six", "Seven", "Eight", "Nine", "Ten", "Eleven", "Twelve",
        "Thirteen", "Fourteen", "Fifteen", "Sixteen", "Seventeen", "Eighteen", "Nineteen" };
    static readonly string[] TensWords = { "", "", "Twenty", "Thirty", "Forty", "Fifty", "Sixty", "Seventy", "Eighty", "Ninety" };
    static string BelowHundred(long n) => n < 20 ? Ones[n] : TensWords[n / 10] + (n % 10 > 0 ? " " + Ones[n % 10] : "");
    static string BelowThousand(long n) =>
        (n >= 100 ? Ones[n / 100] + " Hundred" + (n % 100 > 0 ? " " : "") : "") + (n % 100 > 0 ? BelowHundred(n % 100) : "");

    /// <summary>Indian-style amount in words (crore / lakh / thousand).</summary>
    public static string RupeesInWords(decimal amount)
    {
        var n = (long)Math.Round(Math.Abs(amount), MidpointRounding.AwayFromZero);
        if (n == 0) return "Zero Rupees Only";
        var parts = new List<string>();
        if (n / 10000000 > 0) parts.Add(BelowThousand(n / 10000000) + " Crore");
        if (n % 10000000 / 100000 > 0) parts.Add(BelowHundred(n % 10000000 / 100000) + " Lakh");
        if (n % 100000 / 1000 > 0) parts.Add(BelowHundred(n % 100000 / 1000) + " Thousand");
        if (n % 1000 > 0) parts.Add(BelowThousand(n % 1000));
        return string.Join(" ", parts) + " Rupees Only";
    }

    static async Task<string> NextQuoteNumber(AppDbContext db, int year)
    {
        var prefix = $"Q-{year}-";
        var ids = await db.PortalQuotes.Where(q => q.Id.StartsWith(prefix)).Select(q => q.Id).ToListAsync();
        var max = 0;
        foreach (var id in ids)
            if (int.TryParse(id[prefix.Length..], out var n) && n > max) max = n;
        return $"{prefix}{max + 1:D4}";
    }

    static PortalQuote ToRow(JsonObject b, string id, string owner, string dept, DateTime created, DateTime updated)
    {
        b["id"] = id;
        return new PortalQuote
        {
            Id = id, OwnerEmail = owner, Department = dept, Title = Cut(Str(b, "title"), 300),
            CustomerName = Cut(Str(b, "customerName"), 200), Status = Str(b, "status") ?? "draft",
            FinalAmount = Num(b, "finalAmount"), CreatedAt = created, UpdatedAt = updated, Json = b.ToJsonString()
        };
    }

    static void MapQuotes(WebApplication app)
    {
        var g = app.MapGroup("/api/quotes").RequireAuthorization();

        g.MapGet("/", async (ClaimsPrincipal u, AppDbContext db, string? department) =>
        {
            var q = db.PortalQuotes.AsNoTracking().AsQueryable();
            if (RoleOf(u) == "sales") { var me = EmailOf(u); q = q.Where(x => x.OwnerEmail == me); }
            if (!string.IsNullOrWhiteSpace(department)) q = q.Where(x => x.Department == department);
            return Json(await q.OrderByDescending(x => x.CreatedAt).Select(x => x.Json).ToListAsync());
        });

        g.MapPost("/", async (JsonObject body, ClaimsPrincipal u, AppDbContext db, SettingsService settings) =>
        {
            if (PrepareQuote(body) is { } err) return Bad(err);
            var allowedStatuses = await settings.GetBool(SettingsService.SelfApproval, false) ? SelfApprovalStatuses : SalesQuoteStatuses;
            var dept = Str(body, "department") ?? "";
            if (!(await ActiveDepartments(db)).Contains(dept)) return Bad("Choose an active department first.");
            var status = Str(body, "status") ?? "draft";
            if (!allowedStatuses.Contains(status)) return Bad("A new quote must start as draft or pending.");

            var now = DateTime.UtcNow;
            body["status"] = status;
            body["salesEmployeeId"] = UserId(u);
            body["department"] = dept;
            body["departmentId"] = dept;
            body["createdAt"] = Iso(now);
            body["updatedAt"] = Iso(now);
            body["lastAutoSave"] = Iso(now);
            body["version"] = 1;
            body["versionHistory"] = new JsonArray();
            body["attachments"] = body["attachments"]?.DeepClone() ?? new JsonArray();

            for (var attempt = 0; ; attempt++)
            {
                var row = ToRow(body, await NextQuoteNumber(db, now.Year), EmailOf(u), dept, now, now);
                db.PortalQuotes.Add(row);
                Audit(db, row.OwnerEmail, "Quote created", "Sales", $"{row.Id} for {row.CustomerName}");
                try
                {
                    await db.SaveChangesAsync();
                    return Results.Content(row.Json, "application/json", statusCode: 201);
                }
                catch (DbUpdateException) when (attempt < 3)
                {
                    db.ChangeTracker.Clear();   // another request took this number: try the next one
                }
            }
        }).RequireAuthorization(p => p.RequireRole("Sales"));

        g.MapPut("/{id}", async (string id, JsonObject body, ClaimsPrincipal u, AppDbContext db, SettingsService settings) =>
        {
            var row = await db.PortalQuotes.FindAsync(id);
            if (row is null) return Results.NotFound();
            if (row.OwnerEmail != EmailOf(u)) return Results.StatusCode(403);
            if (PrepareQuote(body) is { } err) return Bad(err);

            var old = JsonNode.Parse(row.Json)!.AsObject();
            var status = Str(body, "status") ?? row.Status;
            var selfApproval = await settings.GetBool(SettingsService.SelfApproval, false);
            if (status != row.Status && !(selfApproval ? SelfApprovalStatuses : SalesQuoteStatuses).Contains(status)) return Bad("Only management can approve or reject a quote.");
            if (status != row.Status && !QuoteStatuses.Contains(status)) return Bad("Unknown status.");

            var now = DateTime.UtcNow;
            var version = (int)Num(old, "version");
            if (version < 1) version = 1;
            var history = (old["versionHistory"] as JsonArray)?.DeepClone() as JsonArray ?? new JsonArray();
            if (old["tests"]?.ToJsonString() != body["tests"]?.ToJsonString() || Num(old, "finalAmount") != Num(body, "finalAmount"))
            {
                history.Add(new JsonObject
                {
                    ["id"] = "ver-" + Guid.NewGuid().ToString("N")[..10],
                    ["version"] = version,
                    ["createdAt"] = old["updatedAt"]?.DeepClone() ?? Iso(now),
                    ["createdBy"] = FullName(u),
                    ["changes"] = "Edited tests or amounts",
                    ["tests"] = old["tests"]?.DeepClone() ?? new JsonArray(),
                    ["totalAmount"] = Num(old, "totalAmount")
                });
                version++;
            }

            body["status"] = status;
            body["salesEmployeeId"] = old["salesEmployeeId"]?.DeepClone();
            body["department"] = row.Department;
            body["departmentId"] = row.Department;
            body["createdAt"] = old["createdAt"]?.DeepClone();
            body["updatedAt"] = Iso(now);
            body["lastAutoSave"] = Iso(now);
            body["version"] = version;
            body["versionHistory"] = history;
            body["attachments"] = body["attachments"]?.DeepClone() ?? old["attachments"]?.DeepClone() ?? new JsonArray();

            var updated = ToRow(body, id, row.OwnerEmail, row.Department, row.CreatedAt, now);
            row.Title = updated.Title; row.CustomerName = updated.CustomerName; row.Status = updated.Status;
            row.FinalAmount = updated.FinalAmount; row.UpdatedAt = now; row.Json = updated.Json;
            Audit(db, row.OwnerEmail, "Quote updated", "Sales", $"{row.Id} v{version}");
            await db.SaveChangesAsync();
            return Results.Content(row.Json, "application/json");
        }).RequireAuthorization(p => p.RequireRole("Sales"));

        g.MapPost("/{id}/duplicate", async (string id, ClaimsPrincipal u, AppDbContext db) =>
        {
            var src = await db.PortalQuotes.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
            if (src is null) return Results.NotFound();
            if (src.OwnerEmail != EmailOf(u)) return Results.StatusCode(403);

            var now = DateTime.UtcNow;
            var copy = JsonNode.Parse(src.Json)!.AsObject();
            copy["title"] = Cut(Str(copy, "title"), 280) + " (Copy)";
            copy["status"] = "draft";
            copy["createdAt"] = Iso(now);
            copy["updatedAt"] = Iso(now);
            copy["lastAutoSave"] = Iso(now);
            copy["version"] = 1;
            copy["versionHistory"] = new JsonArray();

            for (var attempt = 0; ; attempt++)
            {
                var row = ToRow(copy, await NextQuoteNumber(db, now.Year), src.OwnerEmail, src.Department, now, now);
                db.PortalQuotes.Add(row);
                Audit(db, row.OwnerEmail, "Quote duplicated", "Sales", $"{src.Id} as {row.Id}");
                try
                {
                    await db.SaveChangesAsync();
                    return Results.Content(row.Json, "application/json", statusCode: 201);
                }
                catch (DbUpdateException) when (attempt < 3) { db.ChangeTracker.Clear(); }
            }
        }).RequireAuthorization(p => p.RequireRole("Sales"));

        g.MapDelete("/{id}", async (string id, ClaimsPrincipal u, AppDbContext db) =>
        {
            var row = await db.PortalQuotes.FindAsync(id);
            if (row is null) return Results.NotFound();
            if (row.OwnerEmail != EmailOf(u)) return Results.StatusCode(403);
            db.PortalQuotes.Remove(row);
            Audit(db, row.OwnerEmail, "Quote deleted", "Sales", row.Id);
            await db.SaveChangesAsync();
            return Results.NoContent();
        }).RequireAuthorization(p => p.RequireRole("Sales"));
    }

    // ---------------------------------------------------------------- company and bank details
    static void MapCompany(WebApplication app)
    {
        static object Profile(Dictionary<string, string> values) =>
            SettingsService.CompanyFields.ToDictionary(f => f.Field, f => values.GetValueOrDefault(f.Key) ?? f.Default);

        // Printed on every quotation, so any signed-in user may read them
        app.MapGet("/api/company-profile", async (AppDbContext db) =>
            Results.Ok(Profile(await db.AppSettings.AsNoTracking().Where(s => s.Category == "Company" || s.Category == "Bank").ToDictionaryAsync(s => s.Key, s => s.Value))))
            .RequireAuthorization();

        app.MapPut("/api/company-profile", async (JsonObject body, ClaimsPrincipal u, AppDbContext db, SettingsService settings) =>
        {
            var allowed = RoleOf(u) is "admin" or "management" || (RoleOf(u) == "sales" && await settings.GetBool(SettingsService.SalesCanEditCatalogue, false));
            if (!allowed) return Results.StatusCode(403);

            var rows = await db.AppSettings.Where(s => s.Category == "Company" || s.Category == "Bank").ToDictionaryAsync(s => s.Key);
            var changed = new List<string>();
            foreach (var f in SettingsService.CompanyFields)
            {
                if (body[f.Field] is not JsonValue v || !v.TryGetValue<string>(out var raw)) continue;
                var value = raw.Trim();
                var limit = f.Field == "quoteNotes" ? 4000 : 200;
                if (value.Length > limit) return Bad($"{f.Label} is too long ({limit} characters at most).");
                if (f.Field == "name" && value.Length == 0) return Bad("The company name cannot be empty.");
                if (f.Field == "email" && value.Length > 0 && !System.Net.Mail.MailAddress.TryCreate(value, out _)) return Bad("Enter a valid e-mail address.");
                if (f.Field == "bankIfsc" && value.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(value, "^[A-Za-z]{4}0[A-Za-z0-9]{6}$")) return Bad("The IFSC code should be 11 characters, for example KKBK0000422.");
                if (f.Field == "bankIfsc") value = value.ToUpperInvariant();
                if (!rows.TryGetValue(f.Key, out var row)) { row = new AppSetting { Key = f.Key, Category = f.Key.StartsWith("bank.") ? "Bank" : "Company", DataType = "string", Description = f.Label }; db.AppSettings.Add(row); }
                if (row.Value != value) { row.Value = value; row.UpdatedAt = DateTime.UtcNow; row.UpdatedBy = FullName(u); changed.Add(f.Label); }
            }
            if (changed.Count > 0) Audit(db, EmailOf(u), "Company details changed", "Company", string.Join(", ", changed));
            await db.SaveChangesAsync();
            settings.Invalidate();
            return Results.Ok(Profile(await db.AppSettings.AsNoTracking().Where(s => s.Category == "Company" || s.Category == "Bank").ToDictionaryAsync(s => s.Key, s => s.Value)));
        }).RequireAuthorization();
    }

    // ---------------------------------------------------------------- test catalogue helpers
    static string TestKey(JsonObject t) =>
        string.Join("|", new[] { "name", "category", "subcategory", "methodology" }.Select(k => (Str(t, k) ?? "").Trim().ToLowerInvariant()));

    static async Task<bool> IsDuplicateTest(AppDbContext db, JsonObject test, string? exceptId)
    {
        var key = TestKey(test);
        var sameName = await db.LabTests.AsNoTracking().Where(t => t.Name == Str(test, "name") && t.Id != exceptId).Select(t => t.Json).ToListAsync();
        return sameName.Any(j => TestKey(JsonNode.Parse(j)!.AsObject()) == key);
    }

    /// <summary>Checks one test and returns it in the shape the website expects, or null with the reason.</summary>
    static JsonObject? NormalizeTest(JsonObject b, IEnumerable<string> departments, out string? error)
    {
        error = null;
        var name = (Str(b, "name") ?? "").Trim();
        if (name.Length is 0 or > 200) { error = "Test name is required (up to 200 characters)."; return null; }

        var dept = ((Str(b, "department") ?? Str(b, "category")) ?? "").Trim();
        var match = departments.FirstOrDefault(d => string.Equals(d, dept, StringComparison.OrdinalIgnoreCase));
        if (match is null) { error = dept.Length == 0 ? "Choose a department." : $"Unknown department \"{dept}\"."; return null; }

        var priceRaw = b["unitPrice"];
        decimal price;
        if (priceRaw is JsonValue pv && pv.TryGetValue<string>(out var priceText))
        {
            if (!decimal.TryParse(priceText.Replace(",", "").Replace("₹", "").Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out price)) { error = "Price must be a number."; return null; }
        }
        else price = Num(b, "unitPrice");
        if (price < 0 || price > 10_000_000) { error = "Price must be between 0 and 1,00,00,000."; return null; }

        // Turnaround (TAT) is free text, kept and printed exactly as typed, for example "5-7 working days".
        // A bare number from an older version means days.
        string tat;
        var tatNode = b["tat"] ?? b["turnaroundTime"];
        if (tatNode is JsonValue tv && tv.TryGetValue<string>(out var tatText)) tat = Cut(tatText.Trim(), 100);
        else if (tatNode is JsonValue nv && (nv.TryGetValue<decimal>(out var days) || (nv.TryGetValue<double>(out var dd) && (days = (decimal)dd) >= 0))) tat = days > 0 ? $"{days:0.##} working days" : "";
        else tat = "";

        string Field(string key, int max) => Cut((Str(b, key) ?? "").Trim(), max);
        var accreditation = new JsonArray();
        if (b["accreditation"] is JsonArray arr) foreach (var a in arr) { if (a?.ToString() is { Length: > 0 } s) accreditation.Add(Cut(s.Trim(), 100)); }
        else foreach (var part in (Str(b, "accreditation") ?? "").Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) accreditation.Add(Cut(part, 100));

        var active = true;
        if (b["isActive"] is JsonValue av)
        {
            if (av.TryGetValue<bool>(out var flag)) active = flag;
            else if (av.TryGetValue<string>(out var activeText) && activeText.Trim().Length > 0) active = !(activeText.Trim().ToLowerInvariant() is "no" or "false" or "0" or "inactive");
        }

        return new JsonObject
        {
            ["name"] = name,
            ["category"] = match,
            ["department"] = match,
            ["subcategory"] = Field("subcategory", 200) is { Length: > 0 } sub ? sub : Field("productMaterial", 200),
            ["description"] = Field("description", 1000),
            ["unitPrice"] = Math.Round(price, 2),
            ["tat"] = tat,
            ["turnaroundTime"] = int.TryParse(new string(tat.TakeWhile(char.IsDigit).ToArray()), out var firstNumber) ? firstNumber : 0,
            ["accreditation"] = accreditation,
            ["methodology"] = Field("methodology", 200) is { Length: > 0 } m ? m : Field("method", 200),
            ["sampleRequirements"] = Field("sampleRequirements", 200),
            ["isActive"] = active,
            ["popularity"] = 0
        };
    }

    // ---------------------------------------------------------------- reference data
    static void MapReference(WebApplication app)
    {
        // ---- the test catalogue: every test the lab offers, with its price and details
        app.MapGet("/api/tests", async (AppDbContext db, string? department, bool? includeInactive) =>
        {
            var q = db.LabTests.AsNoTracking().AsQueryable();
            if (includeInactive != true) q = q.Where(t => t.IsActive);
            if (!string.IsNullOrWhiteSpace(department)) q = q.Where(t => t.Category == department);
            return Json(await q.OrderBy(t => t.Name).Select(t => t.Json).ToListAsync());
        }).RequireAuthorization();

        static async Task<bool> CanEditCatalogue(ClaimsPrincipal u, SettingsService settings) =>
            RoleOf(u) is "admin" or "management" || (RoleOf(u) == "sales" && await settings.GetBool(SettingsService.SalesCanEditCatalogue, false));

        app.MapPost("/api/tests", async (JsonObject body, ClaimsPrincipal u, AppDbContext db, SettingsService settings) =>
        {
            if (!await CanEditCatalogue(u, settings)) return Results.StatusCode(403);
            var departments = await ActiveDepartments(db);
            var test = NormalizeTest(body, departments, out var error);
            if (test is null) return Bad(error!);
            if (await IsDuplicateTest(db, test, null)) return Results.Conflict(new { error = "A test with the same name, department, product and method already exists." });

            var now = DateTime.UtcNow;
            test["id"] = "test-" + Guid.NewGuid().ToString("N")[..12];
            test["createdAt"] = Iso(now);
            test["updatedAt"] = Iso(now);
            db.LabTests.Add(new LabTest { Id = Str(test, "id")!, Name = Str(test, "name")!, Category = Str(test, "category")!, IsActive = test["isActive"]!.GetValue<bool>(), Json = test.ToJsonString() });
            Audit(db, EmailOf(u), "Test added", "Catalogue", Str(test, "name")!);
            await db.SaveChangesAsync();
            return Results.Content(test.ToJsonString(), "application/json", statusCode: 201);
        }).RequireAuthorization();

        app.MapPut("/api/tests/{id}", async (string id, JsonObject body, ClaimsPrincipal u, AppDbContext db, SettingsService settings) =>
        {
            if (!await CanEditCatalogue(u, settings)) return Results.StatusCode(403);
            var row = await db.LabTests.FindAsync(id);
            if (row is null) return Results.NotFound();
            var departments = await db.Departments.AsNoTracking().Select(d => d.Name).ToListAsync();   // an existing test may sit in a switched-off department
            var test = NormalizeTest(body, departments, out var error);
            if (test is null) return Bad(error!);
            if (await IsDuplicateTest(db, test, id)) return Results.Conflict(new { error = "Another test already has the same name, department, product and method." });

            var old = JsonNode.Parse(row.Json)!.AsObject();
            test["id"] = id;
            test["createdAt"] = old["createdAt"]?.DeepClone();
            test["updatedAt"] = Iso(DateTime.UtcNow);
            row.Name = Str(test, "name")!; row.Category = Str(test, "category")!; row.IsActive = test["isActive"]!.GetValue<bool>(); row.Json = test.ToJsonString();
            Audit(db, EmailOf(u), "Test changed", "Catalogue", row.Name);
            await db.SaveChangesAsync();
            return Results.Content(row.Json, "application/json");
        }).RequireAuthorization();

        // Deleting a test never changes quotations already made: each quote keeps its own copy of the test lines
        app.MapDelete("/api/tests/{id}", async (string id, ClaimsPrincipal u, AppDbContext db, SettingsService settings) =>
        {
            if (!await CanEditCatalogue(u, settings)) return Results.StatusCode(403);
            var row = await db.LabTests.FindAsync(id);
            if (row is null) return Results.NotFound();
            db.LabTests.Remove(row);
            Audit(db, EmailOf(u), "Test deleted", "Catalogue", row.Name);
            await db.SaveChangesAsync();
            return Results.NoContent();
        }).RequireAuthorization();

        // Load many tests at once (the website turns a spreadsheet saved as CSV into this list)
        app.MapPost("/api/tests/import", async (JsonObject body, ClaimsPrincipal u, AppDbContext db, SettingsService settings) =>
        {
            if (!await CanEditCatalogue(u, settings)) return Results.StatusCode(403);
            if (body["rows"] is not JsonArray rows) return Bad("Send the tests as a list called rows.");
            if (rows.Count > 5000) return Bad("Import at most 5,000 tests at a time.");

            var departments = await ActiveDepartments(db);
            var existing = await db.LabTests.AsNoTracking().Select(t => t.Json).ToListAsync();
            var seen = existing.Select(j => TestKey(JsonNode.Parse(j)!.AsObject())).ToHashSet();
            var errors = new List<object>();
            var created = 0; var skipped = 0; var rowNumber = 0;
            var now = DateTime.UtcNow;
            foreach (var node in rows)
            {
                rowNumber++;
                if (node is not JsonObject raw) { errors.Add(new { row = rowNumber, message = "Not a test row." }); continue; }
                var test = NormalizeTest(raw, departments, out var error);
                if (test is null) { errors.Add(new { row = rowNumber, message = error }); continue; }
                if (!seen.Add(TestKey(test))) { skipped++; continue; }
                test["id"] = "test-" + Guid.NewGuid().ToString("N")[..12];
                test["createdAt"] = Iso(now);
                test["updatedAt"] = Iso(now);
                db.LabTests.Add(new LabTest { Id = Str(test, "id")!, Name = Str(test, "name")!, Category = Str(test, "category")!, IsActive = test["isActive"]!.GetValue<bool>(), Json = test.ToJsonString() });
                created++;
            }
            if (created > 0) Audit(db, EmailOf(u), "Tests imported", "Catalogue", $"{created} added, {skipped} already there, {errors.Count} rows with problems");
            await db.SaveChangesAsync();
            return Results.Ok(new { created, skipped, errors });
        }).RequireAuthorization();

        app.MapGet("/api/departments", async (AppDbContext db) => Results.Ok(await ActiveDepartments(db))).RequireAuthorization();
    }

    // ---------------------------------------------------------------- support: samples and complaints
    static readonly string[] ComplaintStatuses = { "open", "in_progress", "resolved", "closed" };
    static readonly string[] ComplaintPriorities = { "low", "medium", "high", "urgent" };

    static void MapSupport(WebApplication app)
    {
        var staff = new[] { "Support", "Management", "Admin" };

        // ---- samples received against a quotation
        var samples = app.MapGroup("/api/samples").RequireAuthorization(p => p.RequireRole(staff));

        samples.MapGet("/", async (AppDbContext db, string? quoteId) =>
        {
            var q = db.PortalSamples.AsNoTracking().AsQueryable();
            if (!string.IsNullOrWhiteSpace(quoteId)) q = q.Where(s => s.QuoteId == quoteId);
            return Json(await q.OrderByDescending(s => s.CreatedAt).Select(s => s.Json).ToListAsync());
        });

        samples.MapPost("/", async (JsonObject body, ClaimsPrincipal u, AppDbContext db) =>
        {
            var quoteId = Str(body, "quoteId") ?? "";
            if (!await db.PortalQuotes.AnyAsync(q => q.Id == quoteId)) return Bad("That quotation does not exist.");
            if (string.IsNullOrWhiteSpace(Str(body, "sampleType"))) return Bad("Sample type is required.");
            if (Num(body, "samplesReceived") < 0 || Num(body, "actualSampleValue") < 0 || Num(body, "originalQuantity") < 0)
                return Bad("Quantities cannot be negative.");

            var now = DateTime.UtcNow;
            body["id"] = "SR-" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
            body["receivedBy"] = FullName(u);
            body["createdAt"] = Iso(now);
            body["updatedAt"] = Iso(now);
            var row = new PortalSample
            {
                Id = Str(body, "id")!, QuoteId = quoteId, CreatedByEmail = EmailOf(u),
                SamplesReceived = (int)Num(body, "samplesReceived"), CreatedAt = now, UpdatedAt = now, Json = body.ToJsonString()
            };
            db.PortalSamples.Add(row);
            Audit(db, row.CreatedByEmail, "Sample recorded", "Support", $"{quoteId}: {row.SamplesReceived} received");
            await db.SaveChangesAsync();
            return Results.Content(row.Json, "application/json", statusCode: 201);
        }).RequireAuthorization(p => p.RequireRole("Support"));

        // ---- customer complaints
        var complaints = app.MapGroup("/api/complaints").RequireAuthorization(p => p.RequireRole(staff));

        complaints.MapGet("/", async (AppDbContext db) =>
            Json(await db.PortalComplaints.AsNoTracking().OrderByDescending(c => c.CreatedAt).Select(c => c.Json).ToListAsync()));

        complaints.MapPost("/", async (JsonObject body, ClaimsPrincipal u, AppDbContext db) =>
        {
            if (string.IsNullOrWhiteSpace(Str(body, "customerName"))) return Bad("Customer name is required.");
            if (string.IsNullOrWhiteSpace(Str(body, "complaintDescription"))) return Bad("Describe the complaint.");
            var email = Str(body, "customerEmail");
            if (!string.IsNullOrWhiteSpace(email) && !System.Net.Mail.MailAddress.TryCreate(email, out _)) return Bad("Enter a valid customer email.");
            var priority = Str(body, "priority") ?? "medium";
            if (!ComplaintPriorities.Contains(priority)) return Bad("Choose a valid priority.");
            var related = Str(body, "relatedQuoteId") ?? "";
            if (related != "" && !await db.PortalQuotes.AnyAsync(q => q.Id == related)) return Bad("The related quotation does not exist.");

            var now = DateTime.UtcNow;
            var prefix = $"TKT-{now.Year}-";
            for (var attempt = 0; ; attempt++)
            {
                var ids = await db.PortalComplaints.Where(c => c.Id.StartsWith(prefix)).Select(c => c.Id).ToListAsync();
                var max = ids.Select(i => int.TryParse(i[prefix.Length..], out var n) ? n : 0).DefaultIfEmpty(0).Max();
                var ticket = $"{prefix}{max + 1:D4}";

                body["id"] = ticket;
                body["ticketNumber"] = ticket;
                body["status"] = "open";
                body["priority"] = priority;
                body["assignedBy"] = FullName(u);
                body["createdAt"] = Iso(now);
                body["updatedAt"] = Iso(now);
                body["attachments"] = body["attachments"]?.DeepClone() ?? new JsonArray();
                body["statusHistory"] = new JsonArray(new JsonObject
                {
                    ["id"] = "ch-" + Guid.NewGuid().ToString("N")[..10], ["fromStatus"] = "", ["toStatus"] = "open",
                    ["timestamp"] = Iso(now), ["changedBy"] = FullName(u), ["notes"] = "Complaint created"
                });
                var row = new PortalComplaint
                {
                    Id = ticket, CreatedByEmail = EmailOf(u), CustomerName = Cut(Str(body, "customerName"), 200), Status = "open",
                    Priority = priority, RelatedQuoteId = related, AssignedTo = Cut(Str(body, "assignedTo"), 200),
                    CreatedAt = now, UpdatedAt = now, Json = body.ToJsonString()
                };
                db.PortalComplaints.Add(row);
                Audit(db, row.CreatedByEmail, "Complaint opened", "Support", $"{ticket} from {row.CustomerName}");
                try
                {
                    await db.SaveChangesAsync();
                    return Results.Content(row.Json, "application/json", statusCode: 201);
                }
                catch (DbUpdateException) when (attempt < 3) { db.ChangeTracker.Clear(); }
            }
        }).RequireAuthorization(p => p.RequireRole("Support"));

        complaints.MapPut("/{id}/status", async (string id, JsonObject body, ClaimsPrincipal u, AppDbContext db) =>
        {
            var row = await db.PortalComplaints.FindAsync(id);
            if (row is null) return Results.NotFound();
            var status = Str(body, "status") ?? "";
            if (!ComplaintStatuses.Contains(status)) return Bad("Unknown status.");

            var now = DateTime.UtcNow;
            var json = JsonNode.Parse(row.Json)!.AsObject();
            var history = (json["statusHistory"] as JsonArray)?.DeepClone() as JsonArray ?? new JsonArray();
            history.Add(new JsonObject
            {
                ["id"] = "ch-" + Guid.NewGuid().ToString("N")[..10], ["fromStatus"] = row.Status, ["toStatus"] = status,
                ["timestamp"] = Iso(now), ["changedBy"] = FullName(u), ["notes"] = Str(body, "notes") ?? ""
            });
            json["status"] = status;
            json["updatedAt"] = Iso(now);
            json["statusHistory"] = history;
            if (status is "resolved" or "closed")
            {
                json["resolvedAt"] = Iso(now);
                if (!string.IsNullOrWhiteSpace(Str(body, "notes"))) json["resolutionNotes"] = Str(body, "notes");
            }
            row.Status = status; row.UpdatedAt = now; row.Json = json.ToJsonString();
            Audit(db, EmailOf(u), "Complaint status changed", "Support", $"{id} -> {status}");
            await db.SaveChangesAsync();
            return Results.Content(row.Json, "application/json");
        }).RequireAuthorization(p => p.RequireRole("Support", "Management"));

        complaints.MapPut("/{id}/assign", async (string id, JsonObject body, ClaimsPrincipal u, AppDbContext db) =>
        {
            var row = await db.PortalComplaints.FindAsync(id);
            if (row is null) return Results.NotFound();
            var to = Cut(Str(body, "assignedTo"), 200).Trim();
            if (to == "") return Bad("Choose who to assign this to.");
            var json = JsonNode.Parse(row.Json)!.AsObject();
            json["assignedTo"] = to;
            json["updatedAt"] = Iso(DateTime.UtcNow);
            row.AssignedTo = to; row.UpdatedAt = DateTime.UtcNow; row.Json = json.ToJsonString();
            Audit(db, EmailOf(u), "Complaint assigned", "Support", $"{id} to {to}");
            await db.SaveChangesAsync();
            return Results.Content(row.Json, "application/json");
        }).RequireAuthorization(p => p.RequireRole("Support", "Management"));

        // ---- numbers for the support dashboard
        app.MapGet("/api/support/stats", async (AppDbContext db) =>
        {
            var today = DateTime.UtcNow.Date;
            var cs = await db.PortalComplaints.AsNoTracking().Select(c => new { c.Status, c.Priority }).ToListAsync();
            var sampleCount = await db.PortalSamples.CountAsync();
            var sampledQuotes = await db.PortalSamples.Select(s => s.QuoteId).Distinct().CountAsync();
            var waiting = await db.PortalQuotes.CountAsync(q => (q.Status == "approved" || q.Status == "completed") && !db.PortalSamples.Any(s => s.QuoteId == q.Id));
            return Results.Ok(new
            {
                sampleRecords = sampleCount,
                sampleRecordsToday = await db.PortalSamples.CountAsync(s => s.CreatedAt >= today),
                quotesWithSamples = sampledQuotes,
                quotesAwaitingSamples = waiting,
                activeComplaints = cs.Count(c => c.Status is "open" or "in_progress"),
                urgentComplaints = cs.Count(c => c.Status is "open" or "in_progress" && c.Priority == "urgent"),
                resolvedComplaints = cs.Count(c => c.Status is "resolved" or "closed")
            });
        }).RequireAuthorization(p => p.RequireRole(staff));
    }

    // ---------------------------------------------------------------- management
    static string ResourceAdvice(int utilization) =>
        utilization >= 100 ? "Over capacity - add resources or redistribute work"
        : utilization >= 90 ? "Near capacity - plan for expansion"
        : utilization >= 70 ? "Good balance - monitor trends"
        : "Under-utilized - redistribute workload";

    static void MapManagement(WebApplication app)
    {
        var mgmt = app.MapGroup("/api/management").RequireAuthorization(p => p.RequireRole("Management", "Admin"));

        // Approve or reject a quotation submitted by sales
        app.MapPut("/api/quotes/{id}/decision", async (string id, JsonObject body, ClaimsPrincipal u, AppDbContext db, SettingsService settings) =>
        {
            var row = await db.PortalQuotes.FindAsync(id);
            if (row is null) return Results.NotFound();
            // Management and admins decide on anyone's quote; a salesperson only on their own, and only when the business allows it
            var selfApproval = RoleOf(u) == "sales" && row.OwnerEmail == EmailOf(u) && await settings.GetBool(SettingsService.SelfApproval, false);
            if (RoleOf(u) is not ("management" or "admin") && !selfApproval) return Results.StatusCode(403);
            var decision = Str(body, "status") ?? "";
            if (decision is not ("approved" or "rejected")) return Bad("Decision must be approved or rejected.");
            var decidable = selfApproval ? new[] { "draft", "pending", "revised" } : new[] { "pending", "revised" };
            if (!decidable.Contains(row.Status)) return Bad("Only quotations waiting for approval can be decided.");

            var now = DateTime.UtcNow;
            var json = JsonNode.Parse(row.Json)!.AsObject();
            json["status"] = decision;
            json["approver"] = FullName(u);
            json["decisionNotes"] = Str(body, "notes") ?? "";
            json["decidedAt"] = Iso(now);
            json["updatedAt"] = Iso(now);
            row.Status = decision; row.UpdatedAt = now; row.Json = json.ToJsonString();
            Audit(db, EmailOf(u), $"Quote {decision}", "Management", $"{id} for {row.CustomerName}");
            await db.SaveChangesAsync();
            return Results.Content(row.Json, "application/json");
        }).RequireAuthorization();

        mgmt.MapGet("/overview", async (AppDbContext db, SettingsService settings, string? department) =>
        {
            var deptNames = await AllDepartments(db);
            var itemsPerPerson = await settings.GetInt(SettingsService.ItemsPerPerson, 10);
            var now = DateTime.UtcNow;
            var monthStart = new DateTime(now.Year, now.Month, 1);
            var prevStart = monthStart.AddMonths(-1);
            static bool IsRevenue(string s) => s is "approved" or "completed";

            var contacts = await db.PortalContacts.AsNoTracking().Select(c => new { c.OwnerEmail, c.Department, c.Status, c.CreatedAt }).ToListAsync();
            var quotes = await db.PortalQuotes.AsNoTracking().Select(q => new { q.OwnerEmail, q.Department, q.Status, q.FinalAmount, q.CreatedAt }).ToListAsync();
            var complaints = await db.PortalComplaints.AsNoTracking().Select(c => new { c.Status, c.RelatedQuoteId }).ToListAsync();
            var quoteDept = await db.PortalQuotes.AsNoTracking().ToDictionaryAsync(q => q.Id, q => q.Department);
            var salesUsers = await db.Users.AsNoTracking().Where(u => u.Role == "sales" && u.IsActive).ToListAsync();
            var supportCount = await db.Users.CountAsync(u => u.Role == "support" && u.IsActive);

            double Conversion(int total, int won) => total == 0 ? 0 : Math.Round(won * 100.0 / total, 1);
            double Approval(IEnumerable<string> statuses)
            {
                var decided = statuses.Where(s => s is "approved" or "completed" or "rejected").ToList();
                return decided.Count == 0 ? 0 : Math.Round(decided.Count(IsRevenue) * 100.0 / decided.Count, 1);
            }
            double Growth(decimal cur, decimal prev) => prev == 0 ? 0 : (double)Math.Round((cur - prev) / prev * 100, 1);

            var inScopeQuotes = string.IsNullOrWhiteSpace(department) ? quotes : quotes.Where(q => q.Department == department).ToList();
            var inScopeContacts = string.IsNullOrWhiteSpace(department) ? contacts : contacts.Where(c => c.Department == department).ToList();

            var departments = deptNames.Select(d =>
            {
                var qs = quotes.Where(q => q.Department == d).ToList();
                var cs = contacts.Where(c => c.Department == d).ToList();
                var staff = qs.Select(q => q.OwnerEmail).Concat(cs.Select(c => c.OwnerEmail)).Distinct().Count();
                return new
                {
                    department = d,
                    totalEmployees = staff,
                    totalQuotes = qs.Count,
                    totalRevenue = qs.Where(q => IsRevenue(q.Status)).Sum(q => q.FinalAmount),
                    averageConversionRate = Conversion(cs.Count, cs.Count(c => c.Status == "closed_won")),
                    efficiency = Approval(qs.Select(q => q.Status)),
                    growth = Growth(
                        qs.Where(q => IsRevenue(q.Status) && q.CreatedAt >= monthStart).Sum(q => q.FinalAmount),
                        qs.Where(q => IsRevenue(q.Status) && q.CreatedAt >= prevStart && q.CreatedAt < monthStart).Sum(q => q.FinalAmount))
                };
            }).ToList();

            var employees = salesUsers.Select(u =>
            {
                var qs = inScopeQuotes.Where(q => q.OwnerEmail == u.Email).ToList();
                var cs = inScopeContacts.Where(c => c.OwnerEmail == u.Email).ToList();
                var revenueQs = qs.Where(q => IsRevenue(q.Status)).ToList();
                var cur = revenueQs.Where(q => q.CreatedAt >= monthStart).Sum(q => q.FinalAmount);
                var prev = revenueQs.Where(q => q.CreatedAt >= prevStart && q.CreatedAt < monthStart).Sum(q => q.FinalAmount);
                var mainDept = qs.Select(q => q.Department).Concat(cs.Select(c => c.Department)).GroupBy(d => d)
                    .OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault() ?? u.Department;
                return new
                {
                    id = u.Id.ToString(), name = $"{u.FirstName} {u.LastName}", email = u.Email, department = mainDept, role = "Sales",
                    quotesCreated = qs.Count, quotesApproved = revenueQs.Count,
                    conversionRate = Conversion(cs.Count, cs.Count(c => c.Status == "closed_won")),
                    revenue = revenueQs.Sum(q => q.FinalAmount),
                    averageQuoteValue = revenueQs.Count == 0 ? 0 : Math.Round(revenueQs.Sum(q => q.FinalAmount) / revenueQs.Count, 2),
                    efficiency = Approval(qs.Select(q => q.Status)),
                    trend = cur > prev ? "up" : cur < prev ? "down" : "stable"
                };
            })
            .Where(e => string.IsNullOrWhiteSpace(department) || e.quotesCreated > 0 || inScopeContacts.Any(c => c.OwnerEmail == e.email))
            .OrderByDescending(e => e.revenue).ThenByDescending(e => e.quotesCreated)
            .Select((e, i) => new { e.id, e.name, e.email, e.department, e.role, e.quotesCreated, e.quotesApproved, e.conversionRate,
                e.revenue, e.averageQuoteValue, e.efficiency, ranking = i + 1, e.trend })
            .ToList();

            var resources = deptNames.Select(d =>
            {
                var open = quotes.Count(q => q.Department == d && q.Status is "draft" or "pending" or "revised")
                         + complaints.Count(c => c.Status is "open" or "in_progress" && quoteDept.TryGetValue(c.RelatedQuoteId ?? "", out var cd) && cd == d);
                var team = Math.Max(1, departments.First(x => x.department == d).totalEmployees + (supportCount > 0 ? 1 : 0));
                var capacity = team * itemsPerPerson;   // open items one person can handle: an admin setting
                var utilization = (int)Math.Round(open * 100.0 / capacity);
                return new { department = d, currentWorkload = open, capacity, utilization, recommendedAction = ResourceAdvice(utilization) };
            }).ToList();

            // Revenue history and a straight-line projection for the next three months
            var history = Enumerable.Range(0, 6).Select(i => monthStart.AddMonths(i - 5)).Select(m => new
            {
                month = m.ToString("MMM yyyy", CultureInfo.InvariantCulture),
                revenue = inScopeQuotes.Where(q => IsRevenue(q.Status) && q.CreatedAt >= m && q.CreatedAt < m.AddMonths(1)).Sum(q => q.FinalAmount)
            }).ToList();
            var ys = history.Select(h => (double)h.revenue).ToArray();
            var xs = Enumerable.Range(0, ys.Length).Select(i => (double)i).ToArray();
            var xMean = xs.Average(); var yMean = ys.Average();
            var denom = xs.Sum(x => (x - xMean) * (x - xMean));
            var slope = denom == 0 ? 0 : xs.Zip(ys, (x, y) => (x - xMean) * (y - yMean)).Sum() / denom;
            var projection = Enumerable.Range(1, 3).Select(i => new
            {
                month = monthStart.AddMonths(i).ToString("MMM yyyy", CultureInfo.InvariantCulture),
                revenue = Math.Max(0, Math.Round((decimal)(yMean + slope * (xs.Length - 1 + i - xMean)), 2))
            }).ToList();

            return Results.Ok(new
            {
                departments, employees, resources,
                forecast = new { history, projection, hasData = ys.Any(y => y > 0) },
                pendingApprovals = inScopeQuotes.Count(q => q.Status is "pending" or "revised")
            });
        });
    }

    // ---------------------------------------------------------------- sales targets
    /// <summary>Monthly targets with achieved amounts worked out from the employee's approved quotations.</summary>
    static object BuildTarget(SalesTargetRow t, AppUser? user, IEnumerable<(DateTime At, decimal Amount)> revenue)
    {
        var now = DateTime.UtcNow;
        var personal = JsonNode.Parse(string.IsNullOrWhiteSpace(t.PersonalTargets) ? "{}" : t.PersonalTargets)!.AsObject();
        var baseTarget = (long)Math.Round(t.AnnualTarget / 12m, MidpointRounding.AwayFromZero);
        var actual = Enumerable.Range(1, 12).ToDictionary(m => m, m => revenue.Where(r => r.At.Year == t.Year && r.At.Month == m).Sum(r => r.Amount));
        bool IsPast(int m) => t.Year < now.Year || (t.Year == now.Year && m < now.Month);
        var shortfallSoFar = Enumerable.Range(1, 12).Where(IsPast).Sum(m => Math.Max(0, baseTarget - actual[m]));
        var remaining = Enumerable.Range(1, 12).Count(m => !IsPast(m));

        var months = Enumerable.Range(1, 12).Select(m =>
        {
            var target = IsPast(m) || remaining == 0 ? baseTarget : baseTarget + (long)Math.Round(shortfallSoFar / remaining, MidpointRounding.AwayFromZero);
            var started = t.Year < now.Year || (t.Year == now.Year && m <= now.Month);
            var got = started ? actual[m] : 0;
            return new
            {
                month = m,
                targetAmount = target,
                adjustedAmount = target != baseTarget ? (long?)target : null,
                actualAmount = got,
                shortfall = started ? Math.Max(0, target - got) : 0,
                personalTarget = personal[m.ToString()] is JsonValue v && v.TryGetValue<decimal>(out var p) ? (decimal?)p : null,
                isAdjusted = target != baseTarget,
                achievementPercentage = started && target > 0 ? (int)Math.Min(100, Math.Round(got / target * 100)) : 0
            };
        }).ToList();

        return new
        {
            id = t.Id.ToString(),
            employeeId = user?.Id.ToString() ?? "",
            employeeName = user is null ? t.EmployeeEmail : $"{user.FirstName} {user.LastName}",
            year = t.Year, annualTarget = t.AnnualTarget, monthlyTargets = months, notes = t.Notes,
            createdBy = t.CreatedBy, createdAt = Iso(t.CreatedAt), updatedAt = Iso(t.UpdatedAt)
        };
    }

    static void MapTargets(WebApplication app)
    {
        app.MapGet("/api/management/sales-staff", async (AppDbContext db) =>
            Results.Ok((await db.Users.AsNoTracking().Where(u => u.Role == "sales" && u.IsActive).OrderBy(u => u.FirstName).ToListAsync())
                .Select(u => new { id = u.Id.ToString(), name = $"{u.FirstName} {u.LastName}", email = u.Email, department = u.Department })))
            .RequireAuthorization(p => p.RequireRole("Management", "Admin"));

        var g = app.MapGroup("/api/targets").RequireAuthorization();

        async Task<List<object>> Build(AppDbContext db, List<SalesTargetRow> rows)
        {
            var emails = rows.Select(r => r.EmployeeEmail).Distinct().ToList();
            var users = await db.Users.AsNoTracking().Where(u => emails.Contains(u.Email)).ToDictionaryAsync(u => u.Email);
            var quotes = await db.PortalQuotes.AsNoTracking()
                .Where(q => emails.Contains(q.OwnerEmail) && (q.Status == "approved" || q.Status == "completed"))
                .Select(q => new { q.OwnerEmail, q.CreatedAt, q.FinalAmount }).ToListAsync();
            return rows.Select(r => BuildTarget(r, users.GetValueOrDefault(r.EmployeeEmail),
                quotes.Where(q => q.OwnerEmail == r.EmployeeEmail).Select(q => (q.CreatedAt, q.FinalAmount)))).ToList();
        }

        g.MapGet("/", async (ClaimsPrincipal u, AppDbContext db, int? year) =>
        {
            var q = db.SalesTargets.AsNoTracking().AsQueryable();
            if (RoleOf(u) == "sales") { var me = EmailOf(u); q = q.Where(t => t.EmployeeEmail == me); }
            else if (RoleOf(u) is not ("management" or "admin")) return Results.StatusCode(403);
            if (year is { } y) q = q.Where(t => t.Year == y);
            return Results.Ok(await Build(db, await q.OrderBy(t => t.Year).ToListAsync()));
        });

        g.MapPost("/", async (JsonObject body, ClaimsPrincipal u, AppDbContext db) =>
        {
            var email = (Str(body, "employeeEmail") ?? "").ToLowerInvariant();
            var emp = await db.Users.FirstOrDefaultAsync(x => x.Email == email && x.Role == "sales");
            if (emp is null) return Bad("Choose a sales employee.");
            var year = (int)Num(body, "year");
            var annual = Num(body, "annualTarget");
            if (year is < 2020 or > 2035) return Bad("Year must be between 2020 and 2035.");
            if (annual <= 0) return Bad("Annual target must be greater than zero.");
            if (await db.SalesTargets.AnyAsync(t => t.EmployeeEmail == email && t.Year == year))
                return Results.Conflict(new { error = "This employee already has a target for that year." });
            var row = new SalesTargetRow { EmployeeEmail = email, Year = year, AnnualTarget = annual, Notes = Cut(Str(body, "notes"), 500), CreatedBy = FullName(u) };
            db.SalesTargets.Add(row);
            Audit(db, EmailOf(u), "Target set", "Management", $"{emp.FirstName} {emp.LastName} {year}: {annual:N0}");
            await db.SaveChangesAsync();
            return Results.Json((await Build(db, new List<SalesTargetRow> { row }))[0], statusCode: 201);
        }).RequireAuthorization(p => p.RequireRole("Management", "Admin"));

        g.MapPut("/{id:int}", async (int id, JsonObject body, ClaimsPrincipal u, AppDbContext db) =>
        {
            var row = await db.SalesTargets.FindAsync(id);
            if (row is null) return Results.NotFound();
            var annual = Num(body, "annualTarget");
            if (annual <= 0) return Bad("Annual target must be greater than zero.");
            row.AnnualTarget = annual;
            row.Notes = Cut(Str(body, "notes"), 500);
            row.UpdatedAt = DateTime.UtcNow;
            Audit(db, EmailOf(u), "Target updated", "Management", $"{row.EmployeeEmail} {row.Year}: {annual:N0}");
            await db.SaveChangesAsync();
            return Results.Ok((await Build(db, new List<SalesTargetRow> { row }))[0]);
        }).RequireAuthorization(p => p.RequireRole("Management", "Admin"));

        g.MapDelete("/{id:int}", async (int id, ClaimsPrincipal u, AppDbContext db) =>
        {
            var row = await db.SalesTargets.FindAsync(id);
            if (row is null) return Results.NotFound();
            db.SalesTargets.Remove(row);
            Audit(db, EmailOf(u), "Target deleted", "Management", $"{row.EmployeeEmail} {row.Year}");
            await db.SaveChangesAsync();
            return Results.NoContent();
        }).RequireAuthorization(p => p.RequireRole("Management", "Admin"));

        // A salesperson can aim higher than the target management set, never lower
        g.MapPut("/{id:int}/personal", async (int id, JsonObject body, ClaimsPrincipal u, AppDbContext db) =>
        {
            var row = await db.SalesTargets.FindAsync(id);
            if (row is null) return Results.NotFound();
            if (row.EmployeeEmail != EmailOf(u)) return Results.StatusCode(403);
            var month = (int)Num(body, "month");
            var amount = Num(body, "amount");
            if (month is < 1 or > 12) return Bad("Month must be between 1 and 12.");
            var built = (await Build(db, new List<SalesTargetRow> { row }))[0];
            var monthTarget = ((dynamic)built).monthlyTargets[month - 1].targetAmount;
            if (amount < (decimal)monthTarget) return Bad($"Your personal target must be at least {(decimal)monthTarget:N0}.");
            var personal = JsonNode.Parse(row.PersonalTargets)!.AsObject();
            personal[month.ToString()] = amount;
            row.PersonalTargets = personal.ToJsonString();
            row.UpdatedAt = DateTime.UtcNow;
            Audit(db, EmailOf(u), "Personal target set", "Sales", $"{row.Year}-{month:D2}: {amount:N0}");
            await db.SaveChangesAsync();
            return Results.Ok((await Build(db, new List<SalesTargetRow> { row }))[0]);
        }).RequireAuthorization(p => p.RequireRole("Sales"));
    }

    // ---------------------------------------------------------------- administration
    static readonly string[] AllRoles = { "sales", "support", "management", "admin" };

    static object UserDto(AppUser u) => new
    {
        id = u.Id.ToString(), username = u.Email.Split('@')[0], email = u.Email, firstName = u.FirstName, lastName = u.LastName,
        role = u.Role, department = u.Department, departmentId = u.DepartmentId, isActive = u.IsActive,
        createdAt = Iso(u.CreatedAt), lastLogin = u.LastLoginAt is { } t ? Iso(t) : null
    };

    static void MapAdmin(WebApplication app)
    {
        var admin = app.MapGroup("/api/admin").RequireAuthorization(p => p.RequireRole("Admin"));

        admin.MapGet("/users", async (AppDbContext db) =>
            Results.Ok((await db.Users.AsNoTracking().OrderBy(u => u.Id).ToListAsync()).Select(UserDto)));

        admin.MapPost("/users", async (AdminUserRequest req, ClaimsPrincipal u, AppDbContext db, SettingsService settings) =>
        {
            var minPassword = await settings.GetInt(SettingsService.MinPasswordLength, 8);
            var email = (req.Email ?? "").Trim().ToLowerInvariant();
            var role = (req.Role ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(req.FirstName) || string.IsNullOrWhiteSpace(req.LastName)) return Bad("First and last name are required.");
            if (!System.Net.Mail.MailAddress.TryCreate(email, out var parsed) || parsed.Address != email) return Bad("Enter a valid email address.");
            if ((req.Password ?? "").Length < minPassword) return Bad($"Password must be at least {minPassword} characters.");
            if (!AllRoles.Contains(role)) return Bad("Unknown role.");
            if (await db.Users.AnyAsync(x => x.Email == email)) return Results.Conflict(new { error = "An account with this email already exists." });
            var user = new AppUser
            {
                Email = email, FirstName = req.FirstName!.Trim(), LastName = req.LastName!.Trim(), Role = role,
                Department = req.Department ?? "", PasswordHash = Services.PasswordHasher.Hash(req.Password!)
            };
            db.Users.Add(user);
            Audit(db, EmailOf(u), "User created", "Administration", $"{email} as {role}");
            await db.SaveChangesAsync();
            return Results.Created($"/api/admin/users/{user.Id}", UserDto(user));
        });

        admin.MapPut("/users/{id:int}", async (int id, AdminUserRequest req, ClaimsPrincipal me, AppDbContext db, SettingsService settings) =>
        {
            var minPassword = await settings.GetInt(SettingsService.MinPasswordLength, 8);
            var user = await db.Users.FindAsync(id);
            if (user is null) return Results.NotFound();
            var selfEdit = user.Email == EmailOf(me);
            if (req.Role is not null)
            {
                var role = req.Role.Trim().ToLowerInvariant();
                if (!AllRoles.Contains(role)) return Bad("Unknown role.");
                if (selfEdit && role != "admin") return Bad("You cannot remove your own admin access.");
                user.Role = role;
            }
            if (req.IsActive is { } active)
            {
                if (selfEdit && !active) return Bad("You cannot disable your own account.");
                user.IsActive = active;
            }
            if (!string.IsNullOrWhiteSpace(req.FirstName)) user.FirstName = req.FirstName.Trim();
            if (!string.IsNullOrWhiteSpace(req.LastName)) user.LastName = req.LastName.Trim();
            if (req.Department is not null) user.Department = req.Department;
            if (!string.IsNullOrEmpty(req.Password))
            {
                if (req.Password.Length < minPassword) return Bad($"Password must be at least {minPassword} characters.");
                user.PasswordHash = Services.PasswordHasher.Hash(req.Password);
            }
            Audit(db, EmailOf(me), "User updated", "Administration", user.Email);
            await db.SaveChangesAsync();
            return Results.Ok(UserDto(user));
        });

        admin.MapDelete("/users/{id:int}", async (int id, ClaimsPrincipal me, AppDbContext db) =>
        {
            var user = await db.Users.FindAsync(id);
            if (user is null) return Results.NotFound();
            if (user.Email == EmailOf(me)) return Bad("You cannot delete your own account.");
            if (await db.PortalContacts.AnyAsync(c => c.OwnerEmail == user.Email) || await db.PortalQuotes.AnyAsync(q => q.OwnerEmail == user.Email))
                return Results.Conflict(new { error = "This user has contacts or quotations. Disable the account instead of deleting it." });
            db.Users.Remove(user);
            Audit(db, EmailOf(me), "User deleted", "Administration", user.Email);
            await db.SaveChangesAsync();
            return Results.NoContent();
        });

        // ---- departments (names stay fixed once created, because quotes and contacts refer to them)
        object DeptDto(Department d, int staff) => new
        {
            id = d.Id.ToString(), name = d.Name, description = d.Description, head = d.Head, budget = d.Budget,
            isActive = d.IsActive, employeeCount = staff, createdAt = Iso(d.CreatedAt), updatedAt = Iso(d.UpdatedAt)
        };

        admin.MapGet("/departments", async (AppDbContext db) =>
        {
            var staffByDept = (await db.PortalQuotes.AsNoTracking().Select(q => new { q.Department, q.OwnerEmail }).ToListAsync())
                .Concat((await db.PortalContacts.AsNoTracking().Select(c => new { c.Department, c.OwnerEmail }).ToListAsync()))
                .GroupBy(x => x.Department).ToDictionary(g => g.Key, g => g.Select(x => x.OwnerEmail).Distinct().Count());
            return Results.Ok((await db.Departments.AsNoTracking().OrderBy(d => d.Id).ToListAsync())
                .Select(d => DeptDto(d, staffByDept.GetValueOrDefault(d.Name))));
        });

        admin.MapPost("/departments", async (DepartmentRequest req, ClaimsPrincipal me, AppDbContext db) =>
        {
            var name = (req.Name ?? "").Trim();
            if (name.Length is 0 or > 100) return Bad("Department name is required (up to 100 characters).");
            if (await db.Departments.AnyAsync(d => d.Name == name)) return Results.Conflict(new { error = "A department with this name already exists." });
            if (req.Budget < 0) return Bad("Budget cannot be negative.");
            var d = new Department { Name = name, Head = Cut(req.Head, 200), Description = Cut(req.Description, 500), Budget = req.Budget ?? 0, IsActive = req.IsActive ?? true };
            db.Departments.Add(d);
            Audit(db, EmailOf(me), "Department created", "Administration", name);
            await db.SaveChangesAsync();
            return Results.Created($"/api/admin/departments/{d.Id}", DeptDto(d, 0));
        });

        admin.MapPut("/departments/{id:int}", async (int id, DepartmentRequest req, ClaimsPrincipal me, AppDbContext db) =>
        {
            var d = await db.Departments.FindAsync(id);
            if (d is null) return Results.NotFound();
            if (req.Name is not null && req.Name.Trim() != d.Name) return Bad("A department cannot be renamed because existing quotes refer to it. Create a new one instead.");
            if (req.Budget < 0) return Bad("Budget cannot be negative.");
            if (req.Head is not null) d.Head = Cut(req.Head, 200);
            if (req.Description is not null) d.Description = Cut(req.Description, 500);
            if (req.Budget is { } b) d.Budget = b;
            if (req.IsActive is { } active) d.IsActive = active;
            d.UpdatedAt = DateTime.UtcNow;
            Audit(db, EmailOf(me), "Department updated", "Administration", d.Name);
            await db.SaveChangesAsync();
            return Results.Ok(DeptDto(d, 0));
        });

        // ---- system settings the server really uses
        admin.MapGet("/settings", async (AppDbContext db) =>
            Results.Ok((await db.AppSettings.AsNoTracking().Where(s => s.Category != "Company" && s.Category != "Bank" && s.Category != "Internal")
                .OrderBy(s => s.Category).ThenBy(s => s.Key).ToListAsync()).Select(s => new
            {
                id = s.Key, key = s.Key, value = s.Value, description = s.Description, category = s.Category, dataType = s.DataType,
                min = s.Min, max = s.Max, isEditable = true, lastModified = Iso(s.UpdatedAt), modifiedBy = s.UpdatedBy
            })));

        admin.MapPut("/settings/{key}", async (string key, JsonObject body, ClaimsPrincipal me, AppDbContext db, SettingsService settings) =>
        {
            var s = await db.AppSettings.FindAsync(key);
            if (s is null) return Results.NotFound();
            var value = (body["value"]?.ToString() ?? "").Trim();
            switch (s.DataType)
            {
                case "number":
                    if (!int.TryParse(value, out var n)) return Bad("Enter a whole number.");
                    if (n < (s.Min ?? int.MinValue) || n > (s.Max ?? int.MaxValue)) return Bad($"Enter a number between {s.Min} and {s.Max}.");
                    value = n.ToString();
                    break;
                case "boolean":
                    if (!bool.TryParse(value, out var flag)) return Bad("Enter true or false.");
                    value = flag.ToString().ToLowerInvariant();
                    break;
            }
            s.Value = value; s.UpdatedAt = DateTime.UtcNow; s.UpdatedBy = FullName(me);
            Audit(db, EmailOf(me), "Setting changed", "Administration", $"{key} = {value}");
            await db.SaveChangesAsync();
            settings.Invalidate();
            return Results.Ok(new { id = s.Key, key = s.Key, value = s.Value, description = s.Description, category = s.Category,
                dataType = s.DataType, min = s.Min, max = s.Max, isEditable = true, lastModified = Iso(s.UpdatedAt), modifiedBy = s.UpdatedBy });
        });

        admin.MapGet("/audit", async (AppDbContext db, int? limit) =>
            Results.Ok((await db.AuditLogs.AsNoTracking().OrderByDescending(a => a.At).Take(Math.Clamp(limit ?? 200, 1, 1000)).ToListAsync())
                .Select(a => new { id = a.Id.ToString(), userId = "", userEmail = a.UserEmail, action = a.Action, module = a.Module,
                    details = a.Details, ipAddress = "", userAgent = "", timestamp = Iso(a.At), success = a.Success })));

        admin.MapGet("/overview", async (AppDbContext db) =>
        {
            var deptNames = await AllDepartments(db);
            var users = await db.Users.AsNoTracking().Select(u => new { u.Role, u.IsActive, u.CreatedAt }).ToListAsync();
            var quotes = await db.PortalQuotes.AsNoTracking().Select(q => new { q.Department, q.Status, q.FinalAmount, q.OwnerEmail }).ToListAsync();
            var owners = await db.PortalContacts.AsNoTracking().Select(c => new { c.Department, c.OwnerEmail }).ToListAsync();
            var recent = await db.AuditLogs.AsNoTracking().OrderByDescending(a => a.At).Take(8).ToListAsync();
            var weekAgo = DateTime.UtcNow.AddDays(-7);
            return Results.Ok(new
            {
                totalUsers = users.Count,
                activeUsers = users.Count(u => u.IsActive),
                newUsersThisWeek = users.Count(u => u.CreatedAt >= weekAgo),
                usersByRole = AllRoles.ToDictionary(r => r, r => users.Count(u => u.Role == r)),
                totalQuotes = quotes.Count,
                totalRevenue = quotes.Where(q => q.Status is "approved" or "completed").Sum(q => q.FinalAmount),
                totalContacts = owners.Count,
                departments = deptNames.Select(d => new
                {
                    name = d,
                    users = quotes.Where(q => q.Department == d).Select(q => q.OwnerEmail)
                        .Concat(owners.Where(c => c.Department == d).Select(c => c.OwnerEmail)).Distinct().Count()
                }),
                recentActivity = recent.Select(a => new { a.Action, a.Module, user = a.UserEmail, at = Iso(a.At), a.Success })
            });
        });
    }

    // ---------------------------------------------------------------- statistics
    static void MapMetrics(WebApplication app)
    {
        app.MapGet("/api/sales/metrics", async (ClaimsPrincipal u, AppDbContext db, string? period, string? department) =>
        {
            period = period is "weekly" or "quarterly" or "annual" ? period : "monthly";
            var cq = db.PortalContacts.AsNoTracking().AsQueryable();
            var qq = db.PortalQuotes.AsNoTracking().AsQueryable();
            if (RoleOf(u) == "sales") { var me = EmailOf(u); cq = cq.Where(c => c.OwnerEmail == me); qq = qq.Where(x => x.OwnerEmail == me); }
            if (!string.IsNullOrWhiteSpace(department)) { cq = cq.Where(c => c.Department == department); qq = qq.Where(x => x.Department == department); }

            var contacts = await cq.Select(c => new { c.Status, c.CreatedAt }).ToListAsync();
            var quotes = await qq.Select(x => new { x.Status, x.FinalAmount, x.CreatedAt }).ToListAsync();

            static bool IsRevenue(string s) => s is "approved" or "completed";
            var now = DateTime.UtcNow;

            // Time buckets, oldest first
            var buckets = new List<(string Label, DateTime From, DateTime To)>();
            switch (period)
            {
                case "weekly":
                    for (var i = 3; i >= 0; i--)
                        buckets.Add(($"Week {4 - i}", now.Date.AddDays(1 - 7 * (i + 1)), now.Date.AddDays(1 - 7 * i)));
                    break;
                case "quarterly":
                    for (var i = 3; i >= 0; i--)
                    {
                        var qStart = new DateTime(now.Year, (now.Month - 1) / 3 * 3 + 1, 1).AddMonths(-3 * i);
                        buckets.Add(($"Q{(qStart.Month - 1) / 3 + 1} {qStart.Year}", qStart, qStart.AddMonths(3)));
                    }
                    break;
                case "annual":
                    for (var i = 2; i >= 0; i--)
                    {
                        var y = new DateTime(now.Year - i, 1, 1);
                        buckets.Add((y.Year.ToString(), y, y.AddYears(1)));
                    }
                    break;
                default:
                    for (var i = 5; i >= 0; i--)
                    {
                        var m = new DateTime(now.Year, now.Month, 1).AddMonths(-i);
                        buckets.Add((m.ToString("MMM", CultureInfo.InvariantCulture), m, m.AddMonths(1)));
                    }
                    break;
            }

            var trend = buckets.Select(b =>
            {
                var cs = contacts.Where(c => c.CreatedAt >= b.From && c.CreatedAt < b.To).ToList();
                var qs = quotes.Where(x => x.CreatedAt >= b.From && x.CreatedAt < b.To).ToList();
                return new
                {
                    month = b.Label,
                    contacts = cs.Count,
                    quotes = qs.Count,
                    revenue = qs.Where(x => IsRevenue(x.Status)).Sum(x => x.FinalAmount),
                    conversionRate = cs.Count == 0 ? 0 : Math.Round(cs.Count(c => c.Status == "closed_won") * 100.0 / cs.Count, 1)
                };
            }).ToList();

            var breakdown = ProgressStatuses.ToDictionary(s => s, s => contacts.Count(c => c.Status == s));
            var won = breakdown["closed_won"];
            var revenueQuotes = quotes.Where(x => IsRevenue(x.Status)).ToList();
            var totalRevenue = revenueQuotes.Sum(x => x.FinalAmount);

            var monthStart = new DateTime(now.Year, now.Month, 1);
            var prevMonthStart = monthStart.AddMonths(-1);
            var revenueThisMonth = quotes.Where(x => IsRevenue(x.Status) && x.CreatedAt >= monthStart).Sum(x => x.FinalAmount);
            var revenuePrevMonth = quotes.Where(x => IsRevenue(x.Status) && x.CreatedAt >= prevMonthStart && x.CreatedAt < monthStart).Sum(x => x.FinalAmount);
            var newContactsThis = contacts.Count(c => c.CreatedAt >= monthStart);
            var newContactsPrev = contacts.Count(c => c.CreatedAt >= prevMonthStart && c.CreatedAt < monthStart);
            static double? Change(decimal now, decimal prev) => prev == 0 ? null : (double)Math.Round((now - prev) / prev * 100, 1);

            return Results.Ok(new
            {
                period,
                totalContacts = contacts.Count,
                totalQuotes = quotes.Count,
                convertedQuotes = revenueQuotes.Count,
                conversionRate = contacts.Count == 0 ? 0 : Math.Round(won * 100.0 / contacts.Count, 1),
                totalRevenue,
                averageQuoteValue = revenueQuotes.Count == 0 ? 0 : Math.Round(totalRevenue / revenueQuotes.Count, 2),
                progressBreakdown = breakdown,
                monthlyTrend = trend,
                dashboard = new
                {
                    totalContacts = contacts.Count,
                    activeQuotes = quotes.Count(x => x.Status is "draft" or "pending" or "revised" or "approved"),
                    conversionRate = contacts.Count == 0 ? 0 : Math.Round(won * 100.0 / contacts.Count, 1),
                    monthlyRevenue = revenueThisMonth,
                    contactsChange = Change(newContactsThis, newContactsPrev),
                    revenueChange = Change(revenueThisMonth, revenuePrevMonth)
                }
            });
        }).RequireAuthorization();
    }
}
