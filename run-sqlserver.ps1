# Starts the API against the local SQL Server Express database "ShivaPortal" (created on first run).
$env:ConnectionStrings__Default = 'Server=localhost\SQLEXPRESS;Database=ShivaPortal;Trusted_Connection=True;TrustServerCertificate=True'
# Development mode: demo accounts, Swagger and a local signing key (production needs real secrets)
$env:ASPNETCORE_ENVIRONMENT = 'Development'
dotnet run --project src/QuotationApi --urls http://localhost:5099
