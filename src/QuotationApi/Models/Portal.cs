namespace QuotationApi.Models;

// Tables used by the React sales portal. Each row keeps a few searchable columns plus the
// portal's full record as JSON, so the portal can add fields without a schema change.

public class AppUser
{
    public int Id { get; set; }
    public string Email { get; set; } = "";
    public string PasswordHash { get; set; } = "";   // PBKDF2, never the plain password
    public string FirstName { get; set; } = "";
    public string LastName { get; set; } = "";
    public string Role { get; set; } = "";           // sales | support | management | admin
    public string Department { get; set; } = "";
    public string DepartmentId { get; set; } = "";
}

public class PortalContact
{
    public string Owner { get; set; } = "";          // user email
    public string Id { get; set; } = "";
    public string CustomerName { get; set; } = "";
    public string Status { get; set; } = "";
    public string Json { get; set; } = "{}";
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public class PortalQuote
{
    public string Owner { get; set; } = "";
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string CustomerName { get; set; } = "";
    public string Status { get; set; } = "";
    public decimal FinalAmount { get; set; }
    public string Json { get; set; } = "{}";
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public record LoginRequest(string Email, string Password);
public record RegisterRequest(string FirstName, string LastName, string Email, string Password, string Role);
