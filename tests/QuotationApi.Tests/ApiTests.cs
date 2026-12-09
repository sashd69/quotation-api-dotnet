using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using QuotationApi.Data;
using QuotationApi.Services;
using Xunit;

namespace QuotationApi.Tests;

/// <summary>Starts the real app against a throw-away SQLite file and exercises it over HTTP.</summary>
public class ApiFactory : WebApplicationFactory<Program>
{
    public string DbFile { get; } = Path.Combine(Path.GetTempPath(), $"portal-test-{Guid.NewGuid():N}.db");
    public string EnvName { get; init; } = "Development";
    public Dictionary<string, string?> Extra { get; init; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(EnvName);
        builder.UseSetting("ConnectionStrings:Default", $"Data Source={DbFile}");
        builder.UseSetting("RateLimit:AuthPerMinute", "1000");
        foreach (var kv in Extra) builder.UseSetting(kv.Key, kv.Value);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        foreach (var f in new[] { DbFile, DbFile + "-shm", DbFile + "-wal" }) try { File.Delete(f); } catch { }
    }
}

public static class Http
{
    public static async Task<HttpClient> SignedIn(this ApiFactory f, string email, string password = "password123")
    {
        var c = f.CreateClient();
        var res = await c.PostAsJsonAsync("/auth/login", new { email, password });
        res.EnsureSuccessStatusCode();
        var token = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    public static async Task<JsonElement> Json(this HttpResponseMessage r) => await r.Content.ReadFromJsonAsync<JsonElement>();

    public static object Quote(string status = "pending", decimal unitPrice = 1000, int qty = 2, string tax = "CGST_SGST", string dept = "Materials") => new
    {
        title = "Test package", customerName = "Acme Labs", taxType = tax, status, department = dept,
        finalAmount = 1, subtotal = 1, tests = new[] { new { testName = "pH", unitPrice, quantity = qty } }
    };
}

public class ApiTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _f;
    public ApiTests(ApiFactory f) => _f = f;

    [Fact]
    public async Task Wrong_password_is_rejected_and_right_one_signs_in()
    {
        var c = _f.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostAsJsonAsync("/auth/login", new { email = "sales@shivaanalyticals.com", password = "nope" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.PostAsJsonAsync("/auth/login", new { email = "sales@shivaanalyticals.com", password = "password123" })).StatusCode);
    }

    [Fact]
    public async Task Endpoints_need_a_token()
    {
        var c = _f.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/quotes")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/admin/users")).StatusCode);
    }

    [Fact]
    public async Task Server_calculates_the_totals_whatever_the_client_sends()
    {
        var sales = await _f.SignedIn("sales@shivaanalyticals.com");
        var res = await sales.PostAsJsonAsync("/api/quotes", Http.Quote(unitPrice: 1000, qty: 2));
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var q = await res.Json();
        Assert.Equal(2000m, q.GetProperty("subtotal").GetDecimal());
        Assert.Equal(180m, q.GetProperty("cgstAmount").GetDecimal());
        Assert.Equal(180m, q.GetProperty("sgstAmount").GetDecimal());
        Assert.Equal(2360m, q.GetProperty("finalAmount").GetDecimal());
        Assert.Equal("Two Thousand Three Hundred Sixty Rupees Only", q.GetProperty("amountInWords").GetString());
        Assert.StartsWith($"Q-{DateTime.UtcNow.Year}-", q.GetProperty("id").GetString());
    }

    [Fact]
    public async Task Interstate_and_lut_quotes_use_the_right_tax()
    {
        var sales = await _f.SignedIn("sales@shivaanalyticals.com");
        var igst = await (await sales.PostAsJsonAsync("/api/quotes", Http.Quote(tax: "IGST"))).Json();
        Assert.Equal(360m, igst.GetProperty("igstAmount").GetDecimal());
        var lut = await (await sales.PostAsJsonAsync("/api/quotes", Http.Quote(tax: "LUT"))).Json();
        Assert.Equal(0m, lut.GetProperty("totalTaxAmount").GetDecimal());
        Assert.Equal(2000m, lut.GetProperty("finalAmount").GetDecimal());
    }

    [Fact]
    public async Task Invalid_quotes_are_refused()
    {
        var sales = await _f.SignedIn("sales@shivaanalyticals.com");
        Assert.Equal(HttpStatusCode.BadRequest, (await sales.PostAsJsonAsync("/api/quotes", new { title = "", customerName = "x", taxType = "IGST", department = "Materials", tests = new[] { new { unitPrice = 1, quantity = 1 } } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await sales.PostAsJsonAsync("/api/quotes", Http.Quote(qty: 0))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await sales.PostAsJsonAsync("/api/quotes", Http.Quote(dept: "Made up"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await sales.PostAsJsonAsync("/api/quotes", Http.Quote(status: "approved"))).StatusCode);
    }

    [Fact]
    public async Task Only_management_can_approve_and_only_pending_quotes()
    {
        var sales = await _f.SignedIn("sales@shivaanalyticals.com");
        var mgmt = await _f.SignedIn("management@shivaanalyticals.com");
        var pending = (await (await sales.PostAsJsonAsync("/api/quotes", Http.Quote("pending"))).Json()).GetProperty("id").GetString();
        var draft = (await (await sales.PostAsJsonAsync("/api/quotes", Http.Quote("draft"))).Json()).GetProperty("id").GetString();

        Assert.Equal(HttpStatusCode.Forbidden, (await sales.PutAsJsonAsync($"/api/quotes/{pending}/decision", new { status = "approved" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await mgmt.PutAsJsonAsync($"/api/quotes/{draft}/decision", new { status = "approved" })).StatusCode);
        var ok = await mgmt.PutAsJsonAsync($"/api/quotes/{pending}/decision", new { status = "approved" });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("approved", (await ok.Json()).GetProperty("status").GetString());
    }

    [Fact]
    public async Task People_can_only_change_their_own_records()
    {
        var owner = await _f.SignedIn("sales@shivaanalyticals.com");
        var reg = await _f.CreateClient().PostAsJsonAsync("/auth/register", new { firstName = "Other", lastName = "Rep", email = "other.rep@example.com", password = "otherpass1", role = "sales" });
        Assert.Equal(HttpStatusCode.Created, reg.StatusCode);
        var other = await _f.SignedIn("other.rep@example.com", "otherpass1");

        var id = (await (await owner.PostAsJsonAsync("/api/quotes", Http.Quote())).Json()).GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.Forbidden, (await other.DeleteAsync($"/api/quotes/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.PutAsJsonAsync($"/api/quotes/{id}", Http.Quote())).StatusCode);
        var theirs = await (await other.GetAsync("/api/quotes")).Json();
        Assert.DoesNotContain(theirs.EnumerateArray(), x => x.GetProperty("id").GetString() == id);
        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync($"/api/quotes/{id}")).StatusCode);
    }

    [Fact]
    public async Task Roles_are_enforced_on_other_areas()
    {
        var sales = await _f.SignedIn("sales@shivaanalyticals.com");
        var support = await _f.SignedIn("support@shivaanalyticals.com");
        var mgmt = await _f.SignedIn("management@shivaanalyticals.com");
        Assert.Equal(HttpStatusCode.Forbidden, (await sales.GetAsync("/api/complaints")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await support.PostAsJsonAsync("/api/quotes", Http.Quote())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await mgmt.GetAsync("/api/admin/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sales.GetAsync("/api/management/overview")).StatusCode);
    }

    [Fact]
    public async Task Complaints_get_ticket_numbers_and_a_status_history()
    {
        var support = await _f.SignedIn("support@shivaanalyticals.com");
        var created = await support.PostAsJsonAsync("/api/complaints", new { customerName = "Acme", customerEmail = "a@acme.com", complaintDescription = "Late report", priority = "urgent" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var ticket = (await created.Json()).GetProperty("id").GetString()!;
        Assert.StartsWith("TKT-", ticket);
        var resolved = await (await support.PutAsJsonAsync($"/api/complaints/{ticket}/status", new { status = "resolved", notes = "Sent" })).Json();
        Assert.Equal(2, resolved.GetProperty("statusHistory").GetArrayLength());
        Assert.True(resolved.TryGetProperty("resolvedAt", out _));
    }

    [Fact]
    public async Task Admin_safety_rules()
    {
        var admin = await _f.SignedIn("admin@shivaanalyticals.com");
        var users = await (await admin.GetAsync("/api/admin/users")).Json();
        var me = users.EnumerateArray().First(u => u.GetProperty("email").GetString() == "admin@shivaanalyticals.com").GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"/api/admin/users/{me}", new { isActive = false })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.DeleteAsync($"/api/admin/users/{me}")).StatusCode);

        var sales = await _f.SignedIn("sales@shivaanalyticals.com");
        await sales.PostAsJsonAsync("/api/quotes", Http.Quote());
        var salesId = users.EnumerateArray().First(u => u.GetProperty("email").GetString() == "sales@shivaanalyticals.com").GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.Conflict, (await admin.DeleteAsync($"/api/admin/users/{salesId}")).StatusCode);
    }

    [Fact]
    public async Task A_disabled_account_stops_working_immediately()
    {
        var admin = await _f.SignedIn("admin@shivaanalyticals.com");
        await _f.CreateClient().PostAsJsonAsync("/auth/register", new { firstName = "Temp", lastName = "User", email = "temp.user@example.com", password = "temppass12", role = "support" });
        var temp = await _f.SignedIn("temp.user@example.com", "temppass12");
        Assert.Equal(HttpStatusCode.OK, (await temp.GetAsync("/api/samples")).StatusCode);

        var users = await (await admin.GetAsync("/api/admin/users")).Json();
        var id = users.EnumerateArray().First(u => u.GetProperty("email").GetString() == "temp.user@example.com").GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/admin/users/{id}", new { isActive = false })).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await temp.GetAsync("/api/samples")).StatusCode);   // the old token no longer works
        Assert.Equal(HttpStatusCode.Unauthorized, (await _f.CreateClient().PostAsJsonAsync("/auth/login", new { email = "temp.user@example.com", password = "temppass12" })).StatusCode);
    }

    [Fact]
    public async Task Settings_change_how_the_server_behaves()
    {
        var admin = await _f.SignedIn("admin@shivaanalyticals.com");
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/admin/settings/auth.minPasswordLength", new { value = "3" })).StatusCode);   // below the allowed range
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/admin/settings/auth.minPasswordLength", new { value = "12" })).StatusCode);
        var weak = await _f.CreateClient().PostAsJsonAsync("/auth/register", new { firstName = "A", lastName = "B", email = "weak@example.com", password = "short12345", role = "sales" });
        Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);   // 10 characters, but 12 are now required
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/admin/settings/auth.minPasswordLength", new { value = "8" })).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/admin/settings/auth.allowSelfSignup", new { value = "false" })).StatusCode);
        var closed = await _f.CreateClient().PostAsJsonAsync("/auth/register", new { firstName = "A", lastName = "B", email = "closed@example.com", password = "longenough1", role = "sales" });
        Assert.Equal(HttpStatusCode.Forbidden, closed.StatusCode);
        await admin.PutAsJsonAsync("/api/admin/settings/auth.allowSelfSignup", new { value = "true" });
    }

    [Fact]
    public async Task Departments_can_be_added_and_switched_off_but_not_renamed()
    {
        var admin = await _f.SignedIn("admin@shivaanalyticals.com");
        var sales = await _f.SignedIn("sales@shivaanalyticals.com");
        var created = await admin.PostAsJsonAsync("/api/admin/departments", new { name = "Textiles", head = "A. Rao" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Json()).GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.Created, (await sales.PostAsJsonAsync("/api/quotes", Http.Quote(dept: "Textiles"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/api/admin/departments", new { name = "Textiles" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"/api/admin/departments/{id}", new { name = "Fabrics" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/admin/departments/{id}", new { isActive = false })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await sales.PostAsJsonAsync("/api/quotes", Http.Quote(dept: "Textiles"))).StatusCode);   // switched off
    }

    [Fact]
    public async Task Management_overview_counts_only_approved_revenue()
    {
        var sales = await _f.SignedIn("sales@shivaanalyticals.com");
        var mgmt = await _f.SignedIn("management@shivaanalyticals.com");
        var before = (await (await mgmt.GetAsync("/api/management/overview?department=Pharmaceutical")).Json()).GetProperty("departments")
            .EnumerateArray().First(d => d.GetProperty("department").GetString() == "Pharmaceutical").GetProperty("totalRevenue").GetDecimal();
        var id = (await (await sales.PostAsJsonAsync("/api/quotes", Http.Quote("pending", 5000, 1, "IGST", "Pharmaceutical"))).Json()).GetProperty("id").GetString();

        var mid = (await (await mgmt.GetAsync("/api/management/overview")).Json()).GetProperty("departments")
            .EnumerateArray().First(d => d.GetProperty("department").GetString() == "Pharmaceutical").GetProperty("totalRevenue").GetDecimal();
        Assert.Equal(before, mid);   // pending quotes are not revenue yet

        await mgmt.PutAsJsonAsync($"/api/quotes/{id}/decision", new { status = "approved" });
        var after = (await (await mgmt.GetAsync("/api/management/overview")).Json()).GetProperty("departments")
            .EnumerateArray().First(d => d.GetProperty("department").GetString() == "Pharmaceutical").GetProperty("totalRevenue").GetDecimal();
        Assert.Equal(before + 5900m, after);   // 5000 plus 18% IGST
    }
}

public class ProductionSafetyTests
{
    private static ApiFactory Prod(Dictionary<string, string?>? extra = null) => new()
    {
        EnvName = "Production",
        Extra = new Dictionary<string, string?> { ["Jwt:Key"] = "a-long-random-production-secret-0123456789", ["Seed:AdminEmail"] = "boss@example.com", ["Seed:AdminPassword"] = "a-strong-password-1" }
            .Concat(extra ?? new()).ToDictionary(k => k.Key, k => k.Value)
    };

    [Fact]
    public async Task Production_has_no_demo_accounts_no_token_shortcut_and_no_swagger()
    {
        using var f = Prod();
        var c = f.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostAsJsonAsync("/auth/login", new { email = "admin@shivaanalyticals.com", password = "password123" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.PostAsJsonAsync("/auth/token", new { username = "x", role = "Management" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync("/swagger/index.html")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/healthz")).StatusCode);
        var boss = await f.SignedIn("boss@example.com", "a-strong-password-1");
        Assert.Equal(HttpStatusCode.OK, (await boss.GetAsync("/api/admin/users")).StatusCode);
    }

    [Fact]
    public void Production_refuses_to_start_without_a_signing_key()
    {
        using var f = new ApiFactory { EnvName = "Production" };
        Assert.ThrowsAny<Exception>(() => f.CreateClient());
    }

    [Fact]
    public async Task Production_only_allows_listed_websites_and_limits_sign_in_attempts()
    {
        using var f = Prod(new() { ["Cors:Origins"] = "https://portal.example.com,*.vercel.app", ["RateLimit:AuthPerMinute"] = "3" });
        var c = f.CreateClient();
        async Task<string?> Origin(string o)
        {
            var req = new HttpRequestMessage(HttpMethod.Options, "/auth/login");
            req.Headers.Add("Origin", o); req.Headers.Add("Access-Control-Request-Method", "POST");
            var res = await c.SendAsync(req);
            return res.Headers.TryGetValues("Access-Control-Allow-Origin", out var v) ? v.First() : null;
        }
        Assert.Equal("https://portal.example.com", await Origin("https://portal.example.com"));
        Assert.Equal("https://my-branch.vercel.app", await Origin("https://my-branch.vercel.app"));
        Assert.Null(await Origin("https://evil.example.net"));
        Assert.Null(await Origin("http://localhost:5173"));   // localhost is development only

        HttpStatusCode last = default;
        for (var i = 0; i < 5; i++) last = (await c.PostAsJsonAsync("/auth/login", new { email = "x@y.com", password = "wrong" })).StatusCode;
        Assert.Equal(HttpStatusCode.TooManyRequests, last);
    }
}

public class ConfigHelpersTests
{
    [Fact]
    public void Render_style_database_urls_become_connection_strings()
    {
        var cs = DbProvider.NormalizeConnectionString("postgres://app:p%40ss@db.example.com:5432/shiva");
        Assert.Equal(DbKind.Postgres, DbProvider.Detect(cs));
        Assert.Contains("Host=db.example.com", cs);
        Assert.Contains("Username=app", cs);
        Assert.Contains("Password=p@ss", cs);
        Assert.Contains("Database=shiva", cs);
    }

    [Theory]
    [InlineData("Server=.\\SQLEXPRESS;Database=x", DbKind.SqlServer)]
    [InlineData("Data Source=quotations.db", DbKind.Sqlite)]
    [InlineData("Host=localhost;Database=x", DbKind.Postgres)]
    public void Provider_is_detected_from_the_connection_string(string cs, DbKind expected) =>
        Assert.Equal(expected, DbProvider.Detect(cs));
}

public class CatalogueTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _f;
    public CatalogueTests(ApiFactory f) => _f = f;

    [Fact]
    public async Task The_test_catalogue_is_loaded_from_inside_the_program()
    {
        var sales = await _f.SignedIn("sales@shivaanalyticals.com");
        var tests = await (await sales.GetAsync("/api/tests")).Json();
        Assert.True(tests.GetArrayLength() >= 15);
    }
}

public class SelfApprovalTests
{
    [Fact]
    public async Task Sales_can_approve_their_own_quotes_only_when_the_business_allows_it()
    {
        using var f = new ApiFactory();
        var sales = await f.SignedIn("sales@shivaanalyticals.com");
        var admin = await f.SignedIn("admin@shivaanalyticals.com");
        var id = (await (await sales.PostAsJsonAsync("/api/quotes", Http.Quote("pending"))).Json()).GetProperty("id").GetString();

        Assert.Equal(HttpStatusCode.Forbidden, (await sales.PutAsJsonAsync($"/api/quotes/{id}/decision", new { status = "approved" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/admin/settings/quotes.selfApproval", new { value = "true" })).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await sales.PutAsJsonAsync($"/api/quotes/{id}/decision", new { status = "approved" })).StatusCode);
        var draft = (await (await sales.PostAsJsonAsync("/api/quotes", Http.Quote("draft"))).Json()).GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.OK, (await sales.PutAsJsonAsync($"/api/quotes/{draft}/decision", new { status = "approved" })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await sales.PostAsJsonAsync("/api/quotes", Http.Quote("approved"))).StatusCode);

        // somebody else's quote is still off limits
        await f.CreateClient().PostAsJsonAsync("/auth/register", new { firstName = "Other", lastName = "Rep", email = "other@example.com", password = "otherpass1", role = "sales" });
        var other = await f.SignedIn("other@example.com", "otherpass1");
        var theirs = (await (await other.PostAsJsonAsync("/api/quotes", Http.Quote("pending"))).Json()).GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.Forbidden, (await sales.PutAsJsonAsync($"/api/quotes/{theirs}/decision", new { status = "approved" })).StatusCode);
    }
}

public class OneLaptopTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "laptop-" + Guid.NewGuid().ToString("N"));
    private readonly string _data, _web, _backups;

    public OneLaptopTests()
    {
        _data = Path.Combine(_root, "Data"); _web = Path.Combine(_root, "wwwroot"); _backups = Path.Combine(_root, "Backups");
        Directory.CreateDirectory(_web);
        File.WriteAllText(Path.Combine(_web, "index.html"), "<html><body>portal</body></html>");
        Directory.CreateDirectory(Path.Combine(_web, "assets"));
        File.WriteAllText(Path.Combine(_web, "assets", "app.js"), "console.log('portal script');");
    }

    private ApiFactory Laptop() => new()
    {
        EnvName = "Production",
        Extra = new()
        {
            ["App:DesktopMode"] = "true", ["App:DataFolder"] = _data, ["App:WebFolder"] = _web, ["App:BackupFolder"] = _backups
        }
    };

    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    [Fact]
    public async Task First_run_creates_the_owners_account_in_the_browser_and_then_closes_sign_up()
    {
        using var f = Laptop();
        var c = f.CreateClient();

        // no password was typed anywhere, no demo accounts, a private key and a recovery file were created
        Assert.True(File.Exists(Path.Combine(_data, "secret.key")));
        var recovery = File.ReadAllText(Path.Combine(_data, "admin-recovery.txt"));
        Assert.Contains("admin@local", recovery);

        var open = await (await c.GetAsync("/api/public-settings")).Json();
        Assert.True(open.GetProperty("allowSelfSignup").GetBoolean());
        Assert.True(open.GetProperty("selfApproval").GetBoolean());
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostAsJsonAsync("/auth/login", new { email = "sales@shivaanalyticals.com", password = "password123" })).StatusCode);

        Assert.Equal(HttpStatusCode.Created, (await c.PostAsJsonAsync("/auth/register", new { firstName = "Dad", lastName = "Owner", email = "dad@example.com", password = "my-long-password", role = "sales" })).StatusCode);
        var closed = await (await c.GetAsync("/api/public-settings")).Json();
        Assert.False(closed.GetProperty("allowSelfSignup").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await c.PostAsJsonAsync("/auth/register", new { firstName = "X", lastName = "Y", email = "x@example.com", password = "another-password", role = "sales" })).StatusCode);

        // he can make a quote and approve it himself
        var dad = await f.SignedIn("dad@example.com", "my-long-password");
        var id = (await (await dad.PostAsJsonAsync("/api/quotes", Http.Quote("pending"))).Json()).GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.OK, (await dad.PutAsJsonAsync($"/api/quotes/{id}/decision", new { status = "approved" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await f.SignedIn("admin@local", recovery.Split("Password: ")[1].Split('\n')[0].Trim())).GetAsync("/api/admin/users").Result.StatusCode);
    }

    [Fact]
    public async Task The_website_is_served_by_the_same_program()
    {
        using var f = Laptop();
        var c = f.CreateClient();
        Assert.Contains("portal", await c.GetStringAsync("/"));
        Assert.Contains("portal", await c.GetStringAsync("/login"));                       // a page the website handles itself
        var script = await c.GetAsync("/assets/app.js");                                    // a real file must be served as itself, not as the page
        Assert.Contains("portal script", await script.Content.ReadAsStringAsync());
        Assert.Contains("javascript", script.Content.Headers.ContentType?.MediaType);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/quotes")).StatusCode);  // the API is not swallowed by the website
    }

    [Fact]
    public async Task Data_survives_a_restart_and_a_backup_is_written()
    {
        string quoteId;
        using (var f = Laptop())
        {
            var c = f.CreateClient();
            await c.PostAsJsonAsync("/auth/register", new { firstName = "Dad", lastName = "Owner", email = "dad@example.com", password = "my-long-password", role = "sales" });
            var dad = await f.SignedIn("dad@example.com", "my-long-password");
            quoteId = (await (await dad.PostAsJsonAsync("/api/quotes", Http.Quote("pending"))).Json()).GetProperty("id").GetString()!;
            await Task.Delay(1500);   // the background job writes today's backup shortly after start
        }

        Assert.True(File.Exists(BackupService.FileFor(_backups, DateTime.Now)), "today's backup should exist");

        using var again = Laptop();
        var dad2 = await again.SignedIn("dad@example.com", "my-long-password");
        var quotes = await (await dad2.GetAsync("/api/quotes")).Json();
        Assert.Contains(quotes.EnumerateArray(), q => q.GetProperty("id").GetString() == quoteId);
    }
}

public class CatalogueManagementTests
{
    private static object Test(string name = "Protein", string dept = "Materials", decimal price = 7500, string method = "Kjeldahl") => new
    {
        name, department = dept, subcategory = "Bakery products", methodology = method, unitPrice = price, turnaroundTime = 8,
        sampleRequirements = "500 g", description = "Crude protein", accreditation = "NABL, ISO 17025"
    };

    [Fact]
    public async Task Tests_can_be_added_changed_and_deleted_by_people_allowed_to_edit_the_catalogue()
    {
        using var f = new ApiFactory();
        var sales = await f.SignedIn("sales@shivaanalyticals.com");
        var mgmt = await f.SignedIn("management@shivaanalyticals.com");
        var admin = await f.SignedIn("admin@shivaanalyticals.com");

        // by default a salesperson may only read the catalogue
        Assert.Equal(HttpStatusCode.Forbidden, (await sales.PostAsJsonAsync("/api/tests", Test())).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/admin/settings/catalogue.salesCanEdit", new { value = "true" })).StatusCode);

        var created = await sales.PostAsJsonAsync("/api/tests", Test());
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var t = await created.Json();
        var id = t.GetProperty("id").GetString();
        Assert.Equal(7500m, t.GetProperty("unitPrice").GetDecimal());
        Assert.Equal("Bakery products", t.GetProperty("subcategory").GetString());
        Assert.Equal(2, t.GetProperty("accreditation").GetArrayLength());

        Assert.Equal(HttpStatusCode.Conflict, (await sales.PostAsJsonAsync("/api/tests", Test())).StatusCode);   // same test twice

        var changed = await sales.PutAsJsonAsync($"/api/tests/{id}", Test(price: 8200));
        Assert.Equal(8200m, (await changed.Json()).GetProperty("unitPrice").GetDecimal());

        var all = await (await sales.GetAsync("/api/tests")).Json();
        Assert.Contains(all.EnumerateArray(), x => x.GetProperty("id").GetString() == id);

        Assert.Equal(HttpStatusCode.NoContent, (await mgmt.DeleteAsync($"/api/tests/{id}")).StatusCode);
        Assert.DoesNotContain((await (await sales.GetAsync("/api/tests")).Json()).EnumerateArray(), x => x.GetProperty("id").GetString() == id);
        Assert.Equal(HttpStatusCode.NotFound, (await sales.DeleteAsync($"/api/tests/{id}")).StatusCode);
    }

    [Fact]
    public async Task Bad_tests_are_refused_with_a_reason()
    {
        using var f = new ApiFactory();
        var admin = await f.SignedIn("admin@shivaanalyticals.com");
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/tests", Test(name: ""))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/tests", Test(dept: "Nowhere"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/tests", Test(price: -5))).StatusCode);
        // turnaround is free text now, so wording such as "2.5 days" is accepted exactly as typed
        var res = await admin.PostAsJsonAsync("/api/tests", new { name = "X", department = "Materials", unitPrice = 10, tat = "2.5 days" });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
    }

    [Fact]
    public async Task Many_tests_can_be_imported_at_once_with_duplicates_and_mistakes_reported()
    {
        using var f = new ApiFactory();
        var admin = await f.SignedIn("admin@shivaanalyticals.com");
        await admin.PostAsJsonAsync("/api/tests", Test("Moisture", "Materials", 500, "Oven drying"));

        var rows = new object[]
        {
            new { name = "Fat", department = "Materials", unitPrice = "1,200", turnaroundTime = "5", methodology = "Soxhlet" },                // price typed with a comma
            new { name = "Moisture", department = "materials", unitPrice = 500, methodology = "Oven drying", subcategory = "Bakery products" }, // already there (department spelled in lower case)
            Test("Moisture", "Materials", 500, "Oven drying"),                                                                                 // already there
            new { name = "Moisture", department = "Materials", unitPrice = 450, methodology = "Oven drying", subcategory = "Dairy" },          // same name but a different product: a new test
            new { name = "Ash", department = "Environmental", unitPrice = 300 },
            new { name = "", department = "Materials", unitPrice = 100 },                                                                       // no name
            new { name = "Lead", department = "Atlantis", unitPrice = 900 },                                                                    // unknown department
            new { name = "Zinc", department = "Materials", unitPrice = "abc" },                                                                 // price not a number
            new { name = "Fat", department = "Materials", unitPrice = 1200, methodology = "Soxhlet" },                                          // repeat inside the file
        };
        var res = await admin.PostAsJsonAsync("/api/tests/import", new { rows });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var r = await res.Json();
        Assert.Equal(3, r.GetProperty("created").GetInt32());   // Fat, Moisture for dairy, Ash
        Assert.Equal(3, r.GetProperty("skipped").GetInt32());   // two Moisture rows that already exist, and the repeated Fat
        var problems = r.GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("row").GetInt32()).ToArray();
        Assert.Equal(new[] { 6, 7, 8 }, problems);

        var fat = (await (await admin.GetAsync("/api/tests")).Json()).EnumerateArray().First(x => x.GetProperty("name").GetString() == "Fat");
        Assert.Equal(1200m, fat.GetProperty("unitPrice").GetDecimal());
        Assert.Equal(5, fat.GetProperty("turnaroundTime").GetInt32());
    }

    [Fact]
    public async Task A_thousand_tests_import_quickly()
    {
        using var f = new ApiFactory();
        var admin = await f.SignedIn("admin@shivaanalyticals.com");
        var rows = Enumerable.Range(1, 1000).Select(i => (object)new { name = $"Parameter {i}", department = "Materials", unitPrice = 100 + i, methodology = "IS 1234" }).ToArray();
        var started = DateTime.UtcNow;
        var res = await admin.PostAsJsonAsync("/api/tests/import", new { rows });
        Assert.Equal(1000, (await res.Json()).GetProperty("created").GetInt32());
        Assert.True((DateTime.UtcNow - started).TotalSeconds < 20);
        Assert.True((await (await admin.GetAsync("/api/tests")).Json()).GetArrayLength() >= 1000);
    }

    [Fact]
    public async Task Inactive_tests_are_hidden_from_quotes_but_kept_in_the_catalogue()
    {
        using var f = new ApiFactory();
        var admin = await f.SignedIn("admin@shivaanalyticals.com");
        var id = (await (await admin.PostAsJsonAsync("/api/tests", Test("Old test"))).Json()).GetProperty("id").GetString();
        await admin.PutAsJsonAsync($"/api/tests/{id}", new { name = "Old test", department = "Materials", unitPrice = 7500, subcategory = "Bakery products", methodology = "Kjeldahl", isActive = false });
        Assert.DoesNotContain((await (await admin.GetAsync("/api/tests")).Json()).EnumerateArray(), x => x.GetProperty("id").GetString() == id);
        Assert.Contains((await (await admin.GetAsync("/api/tests?includeInactive=true")).Json()).EnumerateArray(), x => x.GetProperty("id").GetString() == id);
    }
}

public class LaptopUpgradeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "laptop-up-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private ApiFactory Laptop() => new()
    {
        EnvName = "Production",
        Extra = new() { ["App:DesktopMode"] = "true", ["App:DataFolder"] = Path.Combine(_root, "Data"), ["App:BackupFolder"] = Path.Combine(_root, "Backups") }
    };

    [Fact]
    public async Task Sample_tests_left_by_an_earlier_version_are_removed_but_the_owners_own_tests_stay()
    {
        using (var f = Laptop())
        {
            f.CreateClient();   // starts the app and creates the database
            using var scope = f.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.LabTests.Add(new QuotationApi.Models.LabTest { Id = "550e8400-e29b-41d4-a716-446655440010", Name = "Pesticide Residue Analysis", Category = "Food and agriculture", Json = "{}" });
            db.LabTests.Add(new QuotationApi.Models.LabTest { Id = "test-mine", Name = "My own test", Category = "Materials", Json = "{\"id\":\"test-mine\",\"name\":\"My own test\"}" });
            db.SaveChanges();
        }

        using var again = Laptop();
        again.CreateClient();
        using var scope2 = again.Services.CreateScope();
        var ids = scope2.ServiceProvider.GetRequiredService<AppDbContext>().LabTests.Select(t => t.Id).ToList();
        Assert.Equal(new[] { "test-mine" }, ids);
    }
}

public class LaptopCatalogueTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "laptop-cat-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private ApiFactory Laptop() => new()
    {
        EnvName = "Production",
        Extra = new() { ["App:DesktopMode"] = "true", ["App:DataFolder"] = Path.Combine(_root, "Data"), ["App:BackupFolder"] = Path.Combine(_root, "Backups") }
    };

    [Fact]
    public async Task The_laptop_version_starts_with_no_tests_and_the_owner_adds_their_own_for_good()
    {
        string testId;
        using (var f = Laptop())
        {
            await f.CreateClient().PostAsJsonAsync("/auth/register", new { firstName = "Dad", lastName = "Owner", email = "dad@example.com", password = "my-long-password", role = "sales" });
            var dad = await f.SignedIn("dad@example.com", "my-long-password");
            Assert.Equal(0, (await (await dad.GetAsync("/api/tests")).Json()).GetArrayLength());            // no sample tests
            Assert.True((await (await f.CreateClient().GetAsync("/api/public-settings")).Json()).GetProperty("salesCanEditCatalogue").GetBoolean());

            var res = await dad.PostAsJsonAsync("/api/tests", new { name = "Protein", department = "Pharmaceutical", unitPrice = 7500, methodology = "Kjeldahl", turnaroundTime = 8 });
            Assert.Equal(HttpStatusCode.Created, res.StatusCode);
            testId = (await res.Json()).GetProperty("id").GetString()!;
        }

        using var again = Laptop();   // closed and reopened: the test is still there, and sample tests have not come back
        var dad2 = await again.SignedIn("dad@example.com", "my-long-password");
        var tests = await (await dad2.GetAsync("/api/tests")).Json();
        Assert.Equal(1, tests.GetArrayLength());
        Assert.Equal(testId, tests[0].GetProperty("id").GetString());
    }
}

public class QuoteChangesTests
{
    private static object Line(decimal price, int qty, object? discount = null, string tat = "") => discount is null
        ? new { testName = "Protein", productMaterial = "Bakery", unitPrice = price, quantity = qty, tat }
        : new { testName = "Protein", productMaterial = "Bakery", unitPrice = price, quantity = qty, tat, discountPercent = discount };

    private static object Quote(object[] tests, decimal? discount = null, string tat = "", string tax = "CGST_SGST") => new
    {
        title = "Volume package", customerName = "Heemankshi Bakers", taxType = tax, status = "draft", department = "Materials",
        discountPercent = discount ?? 0m, tat, tests
    };

    [Fact]
    public async Task A_quote_wide_discount_lowers_every_line_and_the_totals_are_worked_out_by_the_server()
    {
        using var f = new ApiFactory();
        var sales = await f.SignedIn("sales@shivaanalyticals.com");
        var res = await sales.PostAsJsonAsync("/api/quotes", Quote(new[] { Line(1000, 10), Line(500, 4) }, discount: 10));
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var q = await res.Json();
        var lines = q.GetProperty("tests").EnumerateArray().ToArray();
        Assert.Equal(900m, lines[0].GetProperty("discountedPrice").GetDecimal());   // 1000 less 10%
        Assert.Equal(9000m, lines[0].GetProperty("totalPrice").GetDecimal());       // 10 samples
        Assert.Equal(450m, lines[1].GetProperty("discountedPrice").GetDecimal());
        Assert.Equal(1800m, lines[1].GetProperty("totalPrice").GetDecimal());
        Assert.Equal(10800m, q.GetProperty("subtotal").GetDecimal());
        Assert.Equal(12744m, q.GetProperty("finalAmount").GetDecimal());            // plus 9% CGST and 9% SGST
        Assert.Equal(10m, q.GetProperty("discountPercent").GetDecimal());
    }

    [Fact]
    public async Task A_test_line_can_have_its_own_discount_and_a_blank_one_follows_the_quote()
    {
        using var f = new ApiFactory();
        var sales = await f.SignedIn("sales@shivaanalyticals.com");
        var q = await (await sales.PostAsJsonAsync("/api/quotes", Quote(new[] { Line(1000, 1, discount: 25), Line(1000, 1) }, discount: 10))).Json();
        var lines = q.GetProperty("tests").EnumerateArray().ToArray();
        Assert.Equal(750m, lines[0].GetProperty("discountedPrice").GetDecimal());   // its own 25%
        Assert.Equal(900m, lines[1].GetProperty("discountedPrice").GetDecimal());   // follows the quote's 10%
    }

    [Fact]
    public async Task Discounts_outside_zero_to_hundred_are_refused()
    {
        using var f = new ApiFactory();
        var sales = await f.SignedIn("sales@shivaanalyticals.com");
        Assert.Equal(HttpStatusCode.BadRequest, (await sales.PostAsJsonAsync("/api/quotes", Quote(new[] { Line(100, 1) }, discount: 101))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await sales.PostAsJsonAsync("/api/quotes", Quote(new[] { Line(100, 1) }, discount: -1))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await sales.PostAsJsonAsync("/api/quotes", Quote(new[] { Line(100, 1, discount: 150) }))).StatusCode);
    }

    [Fact]
    public async Task No_discount_means_the_discounted_price_equals_the_price()
    {
        using var f = new ApiFactory();
        var sales = await f.SignedIn("sales@shivaanalyticals.com");
        var q = await (await sales.PostAsJsonAsync("/api/quotes", Quote(new[] { Line(7500, 1) }))).Json();
        Assert.Equal(7500m, q.GetProperty("tests")[0].GetProperty("discountedPrice").GetDecimal());
        Assert.Equal(8850m, q.GetProperty("finalAmount").GetDecimal());             // the figure on the real Heemankshi quote
    }

    [Fact]
    public async Task The_turnaround_text_on_a_quote_is_kept_exactly_as_typed_and_no_expiry_date_is_needed()
    {
        using var f = new ApiFactory();
        var sales = await f.SignedIn("sales@shivaanalyticals.com");
        var res = await sales.PostAsJsonAsync("/api/quotes", Quote(new[] { Line(100, 1) }, tat: "  5 to 7 working days (urgent: 3)  "));
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);                        // no expiresAt was sent
        Assert.Equal("5 to 7 working days (urgent: 3)", (await res.Json()).GetProperty("tat").GetString());
    }

    [Fact]
    public async Task A_catalogue_test_keeps_its_turnaround_exactly_as_typed()
    {
        using var f = new ApiFactory();
        var admin = await f.SignedIn("admin@shivaanalyticals.com");
        var res = await admin.PostAsJsonAsync("/api/tests", new { name = "Protein", department = "Materials", unitPrice = 7500, tat = "8-10 working days", sampleRequirements = "500 g" });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        Assert.Equal("8-10 working days", (await res.Json()).GetProperty("tat").GetString());

        var legacy = await (await admin.PostAsJsonAsync("/api/tests", new { name = "Fat", department = "Materials", unitPrice = 100, turnaroundTime = 5 })).Json();
        Assert.Equal("5 working days", legacy.GetProperty("tat").GetString());       // a bare number from an older version means days
    }

    [Fact]
    public async Task Company_and_bank_details_have_the_new_email_and_can_be_changed_by_the_owner_only()
    {
        using var f = new ApiFactory();
        var sales = await f.SignedIn("sales@shivaanalyticals.com");
        var admin = await f.SignedIn("admin@shivaanalyticals.com");

        var p = await (await sales.GetAsync("/api/company-profile")).Json();
        Assert.Equal("seetepalli.rao@shivaanalyticals.com", p.GetProperty("email").GetString());
        Assert.Equal("KKBK0000422", p.GetProperty("bankIfsc").GetString());
        Assert.Equal("204044006280", p.GetProperty("bankAccountNumber").GetString());

        Assert.Equal(HttpStatusCode.Forbidden, (await sales.PutAsJsonAsync("/api/company-profile", new { bankBranch = "Hoskote" })).StatusCode);   // not until the owner allows it
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/company-profile", new { bankIfsc = "12345" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/company-profile", new { email = "not an email" })).StatusCode);

        var saved = await (await admin.PutAsJsonAsync("/api/company-profile", new { bankBranch = "Hoskote", bankAccountType = "Current", bankSwift = "KKBKINBB", bankIfsc = "kkbk0000422" })).Json();
        Assert.Equal("Hoskote", saved.GetProperty("bankBranch").GetString());
        Assert.Equal("KKBK0000422", saved.GetProperty("bankIfsc").GetString());      // tidied to capitals
        Assert.Equal("Hoskote", (await (await sales.GetAsync("/api/company-profile")).Json()).GetProperty("bankBranch").GetString());

        // company and bank rows are not mixed into the general settings screen
        var all = await (await admin.GetAsync("/api/admin/settings")).Json();
        Assert.DoesNotContain(all.EnumerateArray(), s => s.GetProperty("key").GetString()!.StartsWith("bank.") || s.GetProperty("key").GetString()!.StartsWith("company."));
    }
}

public class DhanukaSheetTests
{
    // The numbers from the Dhanuka Group offer: sample preparation 950 -> 650, 13 major oxide package 2500 -> 2000, 18% GST
    private static double PercentFor(double price, double discounted) => (1 - discounted / price) * 100;

    [Fact]
    public async Task A_discount_is_per_test_and_typing_a_discounted_price_gives_exactly_that_price()
    {
        using var f = new ApiFactory();
        var sales = await f.SignedIn("sales@shivaanalyticals.com");
        var res = await sales.PostAsJsonAsync("/api/quotes", new
        {
            title = "Techno commercial offer", customerName = "Dhanuka Group", taxType = "IGST", status = "draft", department = "Ores and minerals",
            tests = new object[]
            {
                new { testName = "Sample Preparation", unitPrice = 950, quantity = 1, discountPercent = PercentFor(950, 650) },
                new { testName = "13 Major Oxide Package", unitPrice = 2500, quantity = 1, discountPercent = PercentFor(2500, 2000) },
                new { testName = "Full price test", unitPrice = 400, quantity = 1 }                       // no discount on this one
            }
        });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var q = await res.Json();
        var lines = q.GetProperty("tests").EnumerateArray().ToArray();
        Assert.Equal(650m, lines[0].GetProperty("discountedPrice").GetDecimal());
        Assert.Equal(2000m, lines[1].GetProperty("discountedPrice").GetDecimal());
        Assert.Equal(400m, lines[2].GetProperty("discountedPrice").GetDecimal());     // a line without a discount pays the full price
        Assert.Equal(3050m, q.GetProperty("subtotal").GetDecimal());                  // 650 + 2000 + 400
        Assert.Equal(3599m, q.GetProperty("finalAmount").GetDecimal());               // plus 18% GST
    }

    [Fact]
    public async Task The_notes_that_follow_the_TAT_are_kept_exactly_as_typed_with_their_line_breaks()
    {
        using var f = new ApiFactory();
        var sales = await f.SignedIn("sales@shivaanalyticals.com");
        var notes = "First note.\n\nGST: 18% applicable on Invoice Value.\nPlease pack the samples suitably.";
        var res = await sales.PostAsJsonAsync("/api/quotes", new
        {
            title = "Offer", customerName = "Dhanuka Group", taxType = "IGST", status = "draft", department = "Ores and minerals",
            tat = "4 -5 Working Days", notesAfterTat = notes, tests = new[] { new { testName = "x", unitPrice = 100, quantity = 1 } }
        });
        var q = await res.Json();
        Assert.Equal("4 -5 Working Days", q.GetProperty("tat").GetString());
        Assert.Equal(notes, q.GetProperty("notesAfterTat").GetString());
    }

    [Fact]
    public async Task The_standard_notes_start_as_the_three_paragraphs_from_the_offer_and_can_be_changed()
    {
        using var f = new ApiFactory();
        var admin = await f.SignedIn("admin@shivaanalyticals.com");
        var p = await (await admin.GetAsync("/api/company-profile")).Json();
        var text = p.GetProperty("quoteNotes").GetString()!;
        Assert.Contains("Sample Preparation Charges are not applicable", text);
        Assert.Contains("GST: 18% applicable on Invoice Value as per Govt. Rules", text);
        Assert.Contains("Please pack the samples suitably", text);
        Assert.Equal(3, text.Split(new[] { "\n\n" }, StringSplitOptions.None).Length);

        var saved = await admin.PutAsJsonAsync("/api/company-profile", new { quoteNotes = "Only this note." });
        Assert.Equal("Only this note.", (await saved.Json()).GetProperty("quoteNotes").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/company-profile", new { quoteNotes = new string('x', 4001) })).StatusCode);
    }
}
