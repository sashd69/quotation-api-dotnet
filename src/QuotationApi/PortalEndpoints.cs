using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using QuotationApi.Data;
using QuotationApi.Models;

namespace QuotationApi;

/// <summary>REST endpoints used by the React sales portal. The server owns ids, timestamps, totals and statistics.</summary>
public static class PortalEndpoints
{
    public static readonly string[] Departments =
        { "Food and agriculture", "Ores and minerals", "Materials", "Environmental", "Pharmaceutical" };

    static readonly string[] ProgressStatuses =
        { "initial_call", "offline_meeting", "quotation_phase", "negotiation", "closed_won", "closed_lost" };
    static readonly string[] Priorities = { "low", "medium", "high" };
    static readonly string[] QuoteStatuses = { "draft", "pending", "approved", "rejected", "completed", "revised" };
    // Approving or rejecting a quotation is a management decision, not something its author can do.
    static readonly string[] SalesQuoteStatuses = { "draft", "pending", "revised", "completed" };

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
    static string Iso(DateTime t) => t.ToString("o", CultureInfo.InvariantCulture);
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
            if (!Departments.Contains(dept)) return Bad("Choose a department first.");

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

        decimal subtotal = 0;
        foreach (var node in tests)
        {
            if (node is not JsonObject t) return "Invalid test line.";
            var qty = Num(t, "quantity");
            var price = Num(t, "unitPrice");
            if (qty <= 0 || price < 0) return "Every test needs a quantity above zero and a valid price.";
            var line = Math.Round(qty * price, 2);
            t["totalPrice"] = line;
            subtotal += line;
        }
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

        g.MapPost("/", async (JsonObject body, ClaimsPrincipal u, AppDbContext db) =>
        {
            if (PrepareQuote(body) is { } err) return Bad(err);
            var dept = Str(body, "department") ?? "";
            if (!Departments.Contains(dept)) return Bad("Choose a department first.");
            var status = Str(body, "status") ?? "draft";
            if (!SalesQuoteStatuses.Contains(status)) return Bad("A new quote must start as draft or pending.");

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

        g.MapPut("/{id}", async (string id, JsonObject body, ClaimsPrincipal u, AppDbContext db) =>
        {
            var row = await db.PortalQuotes.FindAsync(id);
            if (row is null) return Results.NotFound();
            if (row.OwnerEmail != EmailOf(u)) return Results.StatusCode(403);
            if (PrepareQuote(body) is { } err) return Bad(err);

            var old = JsonNode.Parse(row.Json)!.AsObject();
            var status = Str(body, "status") ?? row.Status;
            if (status != row.Status && !SalesQuoteStatuses.Contains(status)) return Bad("Only management can approve or reject a quote.");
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

    // ---------------------------------------------------------------- reference data
    static void MapReference(WebApplication app)
    {
        app.MapGet("/api/tests", async (AppDbContext db, string? department) =>
        {
            var q = db.LabTests.AsNoTracking().Where(t => t.IsActive);
            if (!string.IsNullOrWhiteSpace(department)) q = q.Where(t => t.Category == department);
            return Json(await q.OrderBy(t => t.Name).Select(t => t.Json).ToListAsync());
        }).RequireAuthorization();

        app.MapGet("/api/departments", () => Results.Ok(Departments)).RequireAuthorization();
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
