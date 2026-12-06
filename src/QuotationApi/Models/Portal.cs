namespace QuotationApi.Models;

// Tables used by the React sales portal. Each row keeps the columns the server filters and totals on,
// plus the portal's full record as JSON for the nested parts (status history, test lines, versions).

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
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastLoginAt { get; set; }
}

public class PortalContact
{
    public string Id { get; set; } = "";
    public string OwnerEmail { get; set; } = "";
    public string Department { get; set; } = "";
    public string CustomerName { get; set; } = "";
    public string Company { get; set; } = "";
    public string Status { get; set; } = "";         // progress status
    public string Priority { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public string Json { get; set; } = "{}";
}

public class PortalQuote
{
    public string Id { get; set; } = "";             // quote number, e.g. Q-2026-0001
    public string OwnerEmail { get; set; } = "";
    public string Department { get; set; } = "";
    public string Title { get; set; } = "";
    public string CustomerName { get; set; } = "";
    public string Status { get; set; } = "";
    public decimal FinalAmount { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public string Json { get; set; } = "{}";
}

public class LabTest
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Category { get; set; } = "";
    public bool IsActive { get; set; } = true;
    public string Json { get; set; } = "{}";
}

public class PortalComplaint
{
    public string Id { get; set; } = "";             // ticket number, e.g. TKT-2026-0001
    public string CreatedByEmail { get; set; } = "";
    public string CustomerName { get; set; } = "";
    public string Status { get; set; } = "open";
    public string Priority { get; set; } = "medium";
    public string RelatedQuoteId { get; set; } = "";
    public string AssignedTo { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public string Json { get; set; } = "{}";
}

public class PortalSample
{
    public string Id { get; set; } = "";
    public string QuoteId { get; set; } = "";
    public string CreatedByEmail { get; set; } = "";
    public int SamplesReceived { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public string Json { get; set; } = "{}";
}

public class SalesTargetRow
{
    public int Id { get; set; }
    public string EmployeeEmail { get; set; } = "";
    public int Year { get; set; }
    public decimal AnnualTarget { get; set; }
    public string Notes { get; set; } = "";
    public string CreatedBy { get; set; } = "";
    public string PersonalTargets { get; set; } = "{}";   // month number -> amount the employee set for themselves
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public class Department
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Head { get; set; } = "";
    public string Description { get; set; } = "";
    public decimal Budget { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>A setting the server really reads (token lifetime, password rules, ...). Edited by an admin.</summary>
public class AppSetting
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
    public string Description { get; set; } = "";
    public string Category { get; set; } = "";
    public string DataType { get; set; } = "string";   // string | number | boolean
    public int? Min { get; set; }
    public int? Max { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public string UpdatedBy { get; set; } = "";
}

public class AuditLog
{
    public int Id { get; set; }
    public DateTime At { get; set; } = DateTime.UtcNow;
    public string UserEmail { get; set; } = "";
    public string Action { get; set; } = "";
    public string Module { get; set; } = "";
    public string Details { get; set; } = "";
    public bool Success { get; set; } = true;
}

public record AdminUserRequest(string? FirstName, string? LastName, string? Email, string? Password, string? Role, string? Department, bool? IsActive);
public record DepartmentRequest(string? Name, string? Head, string? Description, decimal? Budget, bool? IsActive);
public record LoginRequest(string Email, string Password);
public record RegisterRequest(string FirstName, string LastName, string Email, string Password, string Role);
