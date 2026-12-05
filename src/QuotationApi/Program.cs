using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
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
    scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreated();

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

app.Run();
