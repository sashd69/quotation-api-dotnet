namespace QuotationApi.Data;

public enum DbKind { Sqlite, SqlServer, Postgres }

public static class DbProvider
{
    public static DbKind Detect(string cs)
    {
        if (cs.Contains("Host=", StringComparison.OrdinalIgnoreCase)) return DbKind.Postgres;
        if (cs.Contains("Server=", StringComparison.OrdinalIgnoreCase)) return DbKind.SqlServer;
        return DbKind.Sqlite;
    }

    /// <summary>Hosts such as Render give a postgres://user:password@host:port/database URL; turn it into a normal connection string.</summary>
    public static string NormalizeConnectionString(string cs)
    {
        if (!cs.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) && !cs.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
            return cs;
        var uri = new Uri(cs);
        var parts = uri.UserInfo.Split(':', 2);
        var user = Uri.UnescapeDataString(parts[0]);
        var password = parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : "";
        var port = uri.Port > 0 ? uri.Port : 5432;
        return $"Host={uri.Host};Port={port};Database={uri.AbsolutePath.TrimStart('/')};Username={user};Password={password};SSL Mode=Require;Trust Server Certificate=true";
    }
}

public static class CorsRules
{
    /// <summary>An origin is allowed if it is listed (exact, or "*.example.com" for any subdomain), or is localhost while developing.</summary>
    public static bool IsAllowed(string origin, IEnumerable<string> allowed, bool development)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
        if (development && uri.IsLoopback) return true;
        foreach (var rule in allowed)
        {
            if (rule.StartsWith("*.", StringComparison.Ordinal))
            {
                if (uri.Host.EndsWith(rule[1..], StringComparison.OrdinalIgnoreCase) && uri.Scheme == "https") return true;
            }
            else if (string.Equals(origin.TrimEnd('/'), rule.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
