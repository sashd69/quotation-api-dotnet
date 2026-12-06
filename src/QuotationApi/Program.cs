using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using QuotationApi.Data;
using QuotationApi.Models;
using QuotationApi.Services;

var builder = WebApplication.CreateBuilder(args);

// SQLite by default; set ConnectionStrings:Default to a SQL Server string to switch.
var cs = builder.Configuration.GetConnectionString("Default") ?? "Data Source=quotations.db";
builder.Services.AddDbContext<AppDbContext>(o =>
{
    if (cs.Contains("Server=", StringComparison.OrdinalIgnoreCase)) o.UseSqlServer(cs);
    else o.UseSqlite(cs);
});
builder.Services.AddScoped<ITaxCalculator, TaxCalculator>();
// The React portal runs on a different port in development, so allow it to call this API.
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p
    .SetIsOriginAllowed(origin => new Uri(origin).IsLoopback)
    .AllowAnyHeader().AllowAnyMethod()));

var jwtKey = builder.Configuration["Jwt:Key"] ?? "dev-only-secret-key-change-me-0123456789";
var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey));
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o => o.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = false,
        ValidateAudience = false,
        IssuerSigningKey = key,
        ValidateIssuerSigningKey = true
    });
builder.Services.AddAuthorization();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(o =>
{
    // Adds the "Authorize" button in Swagger so the JWT can be pasted once.
    var bearer = new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" }
    };
    o.AddSecurityDefinition("Bearer", bearer);
    o.AddSecurityRequirement(new OpenApiSecurityRequirement { [bearer] = Array.Empty<string>() });
});
// Show enum values as "Draft"/"Sent" instead of 0/1.
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false)));

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var seedDb = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    seedDb.Database.EnsureCreated();
    // The four demo accounts shown on the portal's sign-in page; passwords are stored hashed.
    if (!seedDb.Users.Any())
    {
        AppUser U(string email, string first, string last, string role, string dept, string deptId) => new()
        {
            Email = email, FirstName = first, LastName = last, Role = role, Department = dept, DepartmentId = deptId,
            PasswordHash = PasswordHasher.Hash("password123")
        };
        seedDb.Users.AddRange(
            U("admin@shivaanalyticals.com", "Admin", "User", "admin", "Food and agriculture", "1"),
            U("sales@shivaanalyticals.com", "Sales", "Representative", "sales", "Ores and minerals", "2"),
            U("support@shivaanalyticals.com", "Support", "Specialist", "support", "Environmental", "4"),
            U("management@shivaanalyticals.com", "Management", "Director", "management", "Pharmaceutical", "5"));
        seedDb.SaveChanges();
    }
}

app.UseCors();

app.UseSwagger();
app.UseSwaggerUI();
app.UseAuthentication();
app.UseAuthorization();

string[] roles = { "Sales", "Support", "Management" };

// DEMO ONLY: issues a token for any username/role so the role-based endpoints can be tried in Swagger.
app.MapPost("/auth/token", (TokenRequest req) =>
{
    if (!roles.Contains(req.Role)) return Results.BadRequest($"Role must be one of: {string.Join(", ", roles)}");
    var claims = new[] { new Claim(ClaimTypes.Name, req.Username), new Claim(ClaimTypes.Role, req.Role) };
    var token = new JwtSecurityToken(claims: claims, expires: DateTime.UtcNow.AddHours(2),
        signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
    return Results.Ok(new { token = new JwtSecurityTokenHandler().WriteToken(token) });
});

var api = app.MapGroup("/api/quotations");

api.MapPost("/", async (CreateQuotationRequest req, AppDbContext db, ITaxCalculator tax) =>
{
    if (string.IsNullOrWhiteSpace(req.CustomerName) || req.Items is null || req.Items.Count == 0)
        return Results.BadRequest("CustomerName and at least one item are required.");
    if (req.Items.Any(i => string.IsNullOrWhiteSpace(i.Description)))
        return Results.BadRequest("Every item needs a description.");

    TaxResult t;
    try { t = tax.Calculate(req.Items.Select(i => new LineItem(i.UnitPrice, i.Quantity, i.GstRate)), req.InterState); }
    catch (ArgumentException ex) { return Results.BadRequest(ex.Message); }

    var q = new Quotation
    {
        CustomerName = req.CustomerName.Trim(),
        InterState = req.InterState,
        Subtotal = t.Subtotal, Cgst = t.Cgst, Sgst = t.Sgst, Igst = t.Igst, Total = t.Total,
        Items = req.Items.Select(i => new QuotationItem
        {
            Description = i.Description, UnitPrice = i.UnitPrice, Quantity = i.Quantity, GstRate = i.GstRate
        }).ToList()
    };
    db.Quotations.Add(q);
    await db.SaveChangesAsync();
    return Results.Created($"/api/quotations/{q.Id}", q);
}).RequireAuthorization(p => p.RequireRole("Sales", "Management"));

api.MapGet("/", async (AppDbContext db, QuotationStatus? status) =>
{
    var query = db.Quotations.AsNoTracking().AsQueryable();
    if (status is not null) query = query.Where(q => q.Status == status);
    return Results.Ok(await query.OrderByDescending(q => q.CreatedAt).ToListAsync());
}).RequireAuthorization();

api.MapGet("/{id:int}", async (int id, AppDbContext db) =>
{
    var q = await db.Quotations.Include(x => x.Items).Include(x => x.ContactLogs)
        .AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
    return q is null ? Results.NotFound() : Results.Ok(q);
}).RequireAuthorization();

api.MapPost("/{id:int}/contact-logs", async (int id, ContactLogRequest req, ClaimsPrincipal user, AppDbContext db) =>
{
    if (string.IsNullOrWhiteSpace(req.Note)) return Results.BadRequest("Note is required.");
    if (!await db.Quotations.AnyAsync(q => q.Id == id)) return Results.NotFound();
    var log = new ContactLog { QuotationId = id, Note = req.Note, CreatedBy = user.Identity?.Name ?? "unknown" };
    db.ContactLogs.Add(log);
    await db.SaveChangesAsync();
    return Results.Created($"/api/quotations/{id}", log);
}).RequireAuthorization(p => p.RequireRole("Sales", "Support", "Management"));

api.MapPatch("/{id:int}/status", async (int id, StatusRequest req, AppDbContext db) =>
{
    var q = await db.Quotations.FindAsync(id);
    if (q is null) return Results.NotFound();
    q.Status = req.Status;
    await db.SaveChangesAsync();
    return Results.Ok(q);
}).RequireAuthorization(p => p.RequireRole("Management"));

// ---- Sales portal: login ----
string RoleClaim(string role) => char.ToUpper(role[0]) + role[1..];

app.MapPost("/auth/login", async (LoginRequest req, AppDbContext db) =>
{
    var email = (req.Email ?? "").Trim().ToLowerInvariant();
    var u = await db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Email == email);
    if (u is null || !PasswordHasher.Verify(req.Password ?? "", u.PasswordHash))
        return Results.Json(new { error = "Invalid email or password" }, statusCode: 401);

    var claims = new[] { new Claim(ClaimTypes.Name, u.Email), new Claim(ClaimTypes.Role, RoleClaim(u.Role)) };
    var jwt = new JwtSecurityToken(claims: claims, expires: DateTime.UtcNow.AddHours(8),
        signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
    return Results.Ok(new
    {
        token = new JwtSecurityTokenHandler().WriteToken(jwt),
        user = new { id = u.Id.ToString(), u.Email, u.FirstName, u.LastName, u.Role, u.Department, u.DepartmentId }
    });
});

// Self-service sign-up. Only Sales and Support can be chosen; Management and Admin accounts are created by an administrator.
app.MapPost("/auth/register", async (RegisterRequest req, AppDbContext db) =>
{
    var first = (req.FirstName ?? "").Trim();
    var last = (req.LastName ?? "").Trim();
    var email = (req.Email ?? "").Trim().ToLowerInvariant();
    var role = (req.Role ?? "").Trim().ToLowerInvariant();

    if (first.Length is 0 or > 100 || last.Length is 0 or > 100) return Results.BadRequest(new { error = "First and last name are required." });
    if (!System.Net.Mail.MailAddress.TryCreate(email, out var parsed) || parsed.Address != email || email.Length > 200)
        return Results.BadRequest(new { error = "Enter a valid email address." });
    if ((req.Password ?? "").Length < 8) return Results.BadRequest(new { error = "Password must be at least 8 characters." });
    if (role is not ("sales" or "support")) return Results.BadRequest(new { error = "Role must be Sales or Support." });
    if (await db.Users.AnyAsync(u => u.Email == email)) return Results.Conflict(new { error = "An account with this email already exists." });

    db.Users.Add(new AppUser
    {
        Email = email, FirstName = first, LastName = last, Role = role,
        PasswordHash = PasswordHasher.Hash(req.Password!)
    });
    try { await db.SaveChangesAsync(); }
    catch (DbUpdateException) { return Results.Conflict(new { error = "An account with this email already exists." }); }
    return Results.Created("/auth/login", new { email, role });
});

// ---- Sales portal: contacts and quotations ----
// GET returns the signed-in user's records; PUT replaces that user's whole list in one transaction.
static string JsonArray(IEnumerable<string> items) => "[" + string.Join(",", items) + "]";
static string Str(JsonElement e, string name) =>
    e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
static decimal Num(JsonElement e, string name) =>
    e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : 0m;
static string Cut(string s, int max) => s.Length <= max ? s : s[..max];

var portal = app.MapGroup("/api/portal").RequireAuthorization();

portal.MapGet("/contacts", async (ClaimsPrincipal user, AppDbContext db) =>
{
    var owner = user.Identity!.Name!;
    var rows = await db.PortalContacts.AsNoTracking().Where(c => c.Owner == owner).OrderBy(c => c.UpdatedAt).Select(c => c.Json).ToListAsync();
    return Results.Content(JsonArray(rows), "application/json");
});

portal.MapPut("/contacts", async (JsonElement body, ClaimsPrincipal user, AppDbContext db) =>
{
    if (body.ValueKind != JsonValueKind.Array) return Results.BadRequest("Expected a JSON array.");
    var owner = user.Identity!.Name!;
    var rows = new List<PortalContact>();
    foreach (var e in body.EnumerateArray())
    {
        var id = Str(e, "id");
        if (id == "") return Results.BadRequest("Every contact needs an id.");
        rows.Add(new PortalContact
        {
            Owner = owner, Id = Cut(id, 100), CustomerName = Cut(Str(e, "customerName"), 200),
            Status = Cut(Str(e, "progressStatus"), 50), Json = e.GetRawText()
        });
    }
    await using var tx = await db.Database.BeginTransactionAsync();
    db.PortalContacts.RemoveRange(db.PortalContacts.Where(c => c.Owner == owner));
    db.PortalContacts.AddRange(rows.DistinctBy(r => r.Id));
    await db.SaveChangesAsync();
    await tx.CommitAsync();
    return Results.Ok(new { saved = rows.Count });
});

portal.MapGet("/quotes", async (ClaimsPrincipal user, AppDbContext db) =>
{
    var owner = user.Identity!.Name!;
    var rows = await db.PortalQuotes.AsNoTracking().Where(q => q.Owner == owner).OrderBy(q => q.UpdatedAt).Select(q => q.Json).ToListAsync();
    return Results.Content(JsonArray(rows), "application/json");
});

portal.MapPut("/quotes", async (JsonElement body, ClaimsPrincipal user, AppDbContext db) =>
{
    if (body.ValueKind != JsonValueKind.Array) return Results.BadRequest("Expected a JSON array.");
    var owner = user.Identity!.Name!;
    var rows = new List<PortalQuote>();
    foreach (var e in body.EnumerateArray())
    {
        var id = Str(e, "id");
        if (id == "") return Results.BadRequest("Every quote needs an id.");
        rows.Add(new PortalQuote
        {
            Owner = owner, Id = Cut(id, 100), Title = Cut(Str(e, "title"), 300), CustomerName = Cut(Str(e, "customerName"), 200),
            Status = Cut(Str(e, "status"), 50), FinalAmount = Num(e, "finalAmount"), Json = e.GetRawText()
        });
    }
    await using var tx = await db.Database.BeginTransactionAsync();
    db.PortalQuotes.RemoveRange(db.PortalQuotes.Where(q => q.Owner == owner));
    db.PortalQuotes.AddRange(rows.DistinctBy(r => r.Id));
    await db.SaveChangesAsync();
    await tx.CommitAsync();
    return Results.Ok(new { saved = rows.Count });
});

app.Run();
