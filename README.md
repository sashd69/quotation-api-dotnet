# Quotation API (ASP.NET Core 8)

REST backend for a quotation / sales workflow: GST calculation, role-based access, contact logs, status tracking.
Mirrors the domain of a React + SQL Server quotation portal I built during an internship, rebuilt in C#/.NET.

**Stack:** C#, ASP.NET Core 8 Minimal APIs, Entity Framework Core (SQLite default, SQL Server via connection string), JWT auth, Swagger, xUnit

## Run
```bash
dotnet run --project src/QuotationApi      # Swagger at /swagger
dotnet test
```
Get a token via `POST /auth/token` (demo endpoint) with role `Sales`, `Support` or `Management`, then click Authorize in Swagger.

## Endpoints
| Method | Route | Roles |
|---|---|---|
| POST | /api/quotations | Sales, Management |
| GET | /api/quotations?status= | any authenticated |
| GET | /api/quotations/{id} | any authenticated |
| POST | /api/quotations/{id}/contact-logs | Sales, Support, Management |
| PATCH | /api/quotations/{id}/status | Management |

## Switch to SQL Server
`ConnectionStrings__Default="Server=...;Database=Quotes;Trusted_Connection=True;TrustServerCertificate=True"`

## Sales portal backend (SQL Server)
The React sales portal can use this API as its database layer.
- `POST /auth/login` checks email and password against the `Users` table (PBKDF2-hashed; four demo accounts are seeded).
- `POST /auth/register` creates an account (name, valid email, 8+ character password, role Sales or Support; duplicate emails are rejected).
- `GET/PUT /api/portal/contacts` and `/api/portal/quotes` load and save the signed-in user's records (JWT required).
- Tables: `Users`, `PortalContacts`, `PortalQuotes` (key columns plus the full record as JSON).

Run it with `./run-sqlserver.ps1`, then start the portal with `VITE_API_URL=http://localhost:5099`.

## Notes
- `/auth/token` is a demo shortcut; a real deployment would use an identity provider.
- Tax logic is isolated in `TaxCalculator` (injected via DI) and covered by xUnit tests.
