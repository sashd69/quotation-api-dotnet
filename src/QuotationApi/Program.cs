using QuotationApi;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using QuotationApi.Data;
using QuotationApi.Models;
using QuotationApi.Services;

var builder = WebApplication.CreateBuilder(args);
var isDev = builder.Environment.IsDevelopment();

// One-laptop version: everything lives in the program's own folder and is only reachable from this computer.
var desktop = builder.Configuration.GetValue("App:DesktopMode", false);
var appFolder = AppContext.BaseDirectory;
var dataFolder = builder.Configuration["App:DataFolder"] is { Length: > 0 } dataOverride ? dataOverride : Path.Combine(appFolder, "Data");
var webFolder = builder.Configuration["App:WebFolder"] is { Length: > 0 } webOverride ? webOverride : Path.Combine(appFolder, "wwwroot");
if (desktop)
{
    Directory.CreateDirectory(dataFolder);
    builder.WebHost.UseUrls($"http://127.0.0.1:{builder.Configuration.GetValue("App:Port", 5099)}");
}
// Hosts such as Render tell the app which port to listen on.
else if (Environment.GetEnvironmentVariable("PORT") is { Length: > 0 } port)
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

// ---- database: PostgreSQL in production (migrations), SQL Server or SQLite for local work ----
var cs = desktop
    ? $"Data Source={Path.Combine(dataFolder, "quotations.db")}"
    : DbProvider.NormalizeConnectionString(builder.Configuration.GetConnectionString("Default")
         ?? Environment.GetEnvironmentVariable("DATABASE_URL") ?? "Data Source=quotations.db");
var provider = DbProvider.Detect(cs);
switch (provider)
{
    case DbKind.Postgres: builder.Services.AddDbContext<AppDbContext>(o => o.UseNpgsql(cs)); break;
    case DbKind.SqlServer: builder.Services.AddDbContext<AppDbContext>(o => o.UseSqlServer(cs)); break;
    default:
        // SQLite uses its own context (and migrations); the rest of the app still asks for AppDbContext
        builder.Services.AddDbContext<AppDbContextSqlite>(o => o.UseSqlite(cs));
        builder.Services.AddScoped<AppDbContext>(sp => sp.GetRequiredService<AppDbContextSqlite>());
        break;
}
if (desktop)
{
    var backupFolder = builder.Configuration["App:BackupFolder"] is { Length: > 0 } custom ? custom : Path.Combine(Path.GetDirectoryName(dataFolder.TrimEnd(Path.DirectorySeparatorChar)) ?? appFolder, "Backups");
    builder.Services.AddHostedService(sp => new BackupService(sp.GetRequiredService<IServiceScopeFactory>(), backupFolder, sp.GetRequiredService<ILogger<BackupService>>()));
}
builder.Services.AddScoped<ITaxCalculator, TaxCalculator>();
builder.Services.AddMemoryCache();
builder.Services.AddScoped<SettingsService>();

// ---- CORS: only the sites listed in Cors:Origins (plus localhost while developing) ----
var allowedOrigins = (builder.Configuration["Cors:Origins"] ?? "")
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p
    .SetIsOriginAllowed(origin => CorsRules.IsAllowed(origin, allowedOrigins, isDev))
    .AllowAnyHeader().AllowAnyMethod()));

// ---- sign-in tokens ----
var jwtKey = builder.Configuration["Jwt:Key"];
if (string.IsNullOrWhiteSpace(jwtKey) && desktop)
{
    // Created once on first start and kept next to the database
    var keyFile = Path.Combine(dataFolder, "secret.key");
    if (!File.Exists(keyFile)) File.WriteAllText(keyFile, Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(48)));
    jwtKey = File.ReadAllText(keyFile).Trim();
}
if (string.IsNullOrWhiteSpace(jwtKey))
{
    if (!isDev) throw new InvalidOperationException("Jwt:Key must be set (at least 32 characters) outside development.");
    jwtKey = "dev-only-secret-key-change-me-0123456789";
}
if (jwtKey.Length < 32) throw new InvalidOperationException("Jwt:Key must be at least 32 characters.");
var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey));
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o =>
    {
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = false,
            ValidateAudience = false,
            IssuerSigningKey = key,
            ValidateIssuerSigningKey = true,
            ClockSkew = TimeSpan.FromMinutes(1)
        };
        // A disabled or deleted account stops working straight away, not when its token expires.
        o.Events = new JwtBearerEvents
        {
            OnTokenValidated = async ctx =>
            {
                var id = ctx.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
                if (!int.TryParse(id, out var userId)) return;   // tokens without a user id (development tokens)
                var db = ctx.HttpContext.RequestServices.GetRequiredService<AppDbContext>();
                if (!await db.Users.AsNoTracking().AnyAsync(u => u.Id == userId && u.IsActive))
                    ctx.Fail("Account is disabled or no longer exists.");
            }
        };
    });
builder.Services.AddAuthorization();

// ---- limit password guessing and sign-up spam ----
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy("auth", ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = builder.Configuration.GetValue("RateLimit:AuthPerMinute", 10), Window = TimeSpan.FromMinutes(1) }));
});
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownNetworks.Clear();   // the host's proxy sits in front of the app
    o.KnownProxies.Clear();
});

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

// ---- create or update the database, then add the starting data ----
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    if (provider == DbKind.SqlServer) db.Database.EnsureCreated();   // quick local development database
    else db.Database.Migrate();                                      // versioned schema changes (PostgreSQL and SQLite)
    SeedData.Run(db, app.Configuration, isDev, desktop, dataFolder, app.Logger);
}

app.UseForwardedHeaders();

// The one-laptop version serves the website itself, so there is a single thing to start
var serveSite = desktop && Directory.Exists(webFolder);
var siteFiles = serveSite ? new Microsoft.Extensions.FileProviders.PhysicalFileProvider(webFolder) : null;
if (serveSite)
{
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = siteFiles });
    app.UseStaticFiles(new StaticFileOptions { FileProvider = siteFiles });
}

// Static files must come before routing, otherwise the catch-all page route would shadow real files
app.UseRouting();

app.UseCors();
app.UseRateLimiter();
app.Use(async (ctx, next) =>
{
    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
    ctx.Response.Headers["X-Frame-Options"] = "DENY";
    ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
    await next();
});

if (isDev || app.Configuration.GetValue("Swagger:Enabled", false))
{
    app.UseSwagger();
    app.UseSwaggerUI();
}
app.UseAuthentication();
app.UseAuthorization();

// Used by the host to see whether the app and its database are healthy.
app.MapGet("/healthz", async (AppDbContext db) =>
    await db.Database.CanConnectAsync() ? Results.Ok(new { status = "ok" }) : Results.StatusCode(503));

string[] roles = { "Sales", "Support", "Management" };

// DEVELOPMENT ONLY: issues a token for any username/role so the older endpoints can be tried in Swagger.
// It is never mapped in production, where it would let anyone act as any role.
if (isDev)
{
    app.MapPost("/auth/token", (TokenRequest req) =>
    {
        if (!roles.Contains(req.Role)) return Results.BadRequest($"Role must be one of: {string.Join(", ", roles)}");
        var claims = new[] { new Claim(ClaimTypes.Name, req.Username), new Claim(ClaimTypes.Role, req.Role) };
        var token = new JwtSecurityToken(claims: claims, expires: DateTime.UtcNow.AddHours(2),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
        return Results.Ok(new { token = new JwtSecurityTokenHandler().WriteToken(token) });
    });
}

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

// ---- Sales portal: login and sign-up ----
string RoleClaim(string role) => char.ToUpper(role[0]) + role[1..];

app.MapPost("/auth/login", async (LoginRequest req, AppDbContext db, SettingsService settings) =>
{
    var email = (req.Email ?? "").Trim().ToLowerInvariant();
    var u = await db.Users.FirstOrDefaultAsync(x => x.Email == email);
    if (u is null || !u.IsActive || !PasswordHasher.Verify(req.Password ?? "", u.PasswordHash))
    {
        PortalEndpoints.Audit(db, email, "Sign in failed", "Authentication", "Wrong email or password, or account disabled", ok: false);
        await db.SaveChangesAsync();
        return Results.Json(new { error = "Invalid email or password" }, statusCode: 401);
    }

    u.LastLoginAt = DateTime.UtcNow;
    PortalEndpoints.Audit(db, u.Email, "Signed in", "Authentication", u.Role);
    await db.SaveChangesAsync();
    return Results.Ok(IssueLogin(u, await settings.GetInt(SettingsService.TokenHours, 8)));
}).RequireRateLimiting("auth");

object IssueLogin(AppUser u, int hours)
{
    var claims = new[]
    {
        new Claim(ClaimTypes.Name, u.Email), new Claim(ClaimTypes.Role, RoleClaim(u.Role)),
        new Claim(ClaimTypes.NameIdentifier, u.Id.ToString()),
        new Claim(ClaimTypes.GivenName, u.FirstName), new Claim(ClaimTypes.Surname, u.LastName)
    };
    var jwt = new JwtSecurityToken(claims: claims, expires: DateTime.UtcNow.AddHours(hours),
        signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
    return new
    {
        token = new JwtSecurityTokenHandler().WriteToken(jwt),
        user = new { id = u.Id.ToString(), u.Email, u.FirstName, u.LastName, u.Role, u.Department, u.DepartmentId }
    };
}

// Self-service sign-up. Only Sales and Support can be chosen; Management and Admin accounts are created by an administrator.
app.MapPost("/auth/register", async (RegisterRequest req, AppDbContext db, SettingsService settings) =>
{
    if (!await settings.GetBool(SettingsService.AllowSelfSignup, true))
        return Results.Json(new { error = "Sign-up is closed. Ask an administrator for an account." }, statusCode: 403);

    var first = (req.FirstName ?? "").Trim();
    var last = (req.LastName ?? "").Trim();
    var email = (req.Email ?? "").Trim().ToLowerInvariant();
    var role = (req.Role ?? "").Trim().ToLowerInvariant();
    var minPassword = await settings.GetInt(SettingsService.MinPasswordLength, 8);

    if (first.Length is 0 or > 100 || last.Length is 0 or > 100) return Results.BadRequest(new { error = "First and last name are required." });
    if (!System.Net.Mail.MailAddress.TryCreate(email, out var parsed) || parsed.Address != email || email.Length > 200)
        return Results.BadRequest(new { error = "Enter a valid email address." });
    if ((req.Password ?? "").Length < minPassword) return Results.BadRequest(new { error = $"Password must be at least {minPassword} characters." });
    if (role is not ("sales" or "support") || (desktop && role != "sales")) return Results.BadRequest(new { error = desktop ? "Role must be Sales." : "Role must be Sales or Support." });
    if (await db.Users.AnyAsync(u => u.Email == email)) return Results.Conflict(new { error = "An account with this email already exists." });

    db.Users.Add(new AppUser
    {
        Email = email, FirstName = first, LastName = last, Role = role,
        PasswordHash = PasswordHasher.Hash(req.Password!)
    });
    PortalEndpoints.Audit(db, email, "Account created", "Authentication", role);
    try { await db.SaveChangesAsync(); }
    catch (DbUpdateException) { return Results.Conflict(new { error = "An account with this email already exists." }); }

    // One-laptop version: once the owner has made their account, close sign-up (an admin can reopen it)
    if (desktop && await db.Users.CountAsync(x => x.Role != "admin") == 1)
    {
        var flag = await db.AppSettings.FindAsync(SettingsService.AllowSelfSignup);
        if (flag is not null) { flag.Value = "false"; flag.UpdatedAt = DateTime.UtcNow; flag.UpdatedBy = "System"; await db.SaveChangesAsync(); settings.Invalidate(); }
    }
    return Results.Created("/auth/login", new { email, role });
}).RequireRateLimiting("auth");

PortalEndpoints.Map(app);

// What the website needs to know before anyone signs in
app.MapGet("/api/public-settings", async (SettingsService settings, AppDbContext db) => Results.Ok(new
{
    allowSelfSignup = await settings.GetBool(SettingsService.AllowSelfSignup, true),
    selfApproval = await settings.GetBool(SettingsService.SelfApproval, false),
    salesCanEditCatalogue = await settings.GetBool(SettingsService.SalesCanEditCatalogue, false),
    firstRun = desktop && !await db.Users.AnyAsync(u => u.Role != "admin"),
    signupRoles = desktop ? new[] { "sales" } : new[] { "sales", "support" },
    showDemoAccounts = app.Configuration.GetValue("Seed:DemoUsers", isDev && !desktop)
}));

// Page addresses the website handles itself (anything that is not an API call)
if (serveSite) app.MapFallbackToFile("{**path:regex(^(?!api/|auth/|healthz).*$)}", "index.html", new StaticFileOptions { FileProvider = siteFiles });

app.Run();

// Lets the integration tests start the whole app.
public partial class Program { }
