# Quotation API (ASP.NET Core 8)

REST backend for a quotation / sales workflow: GST calculation, role-based access, contact logs, status tracking.
Mirrors the domain of a React + SQL Server quotation portal I built during an internship, rebuilt in C#/.NET.

**Stack:** C#, ASP.NET Core 8 Minimal APIs, Entity Framework Core (PostgreSQL in production; SQL Server or SQLite locally), JWT auth, Swagger, xUnit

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
The React sales portal (`shiva-analyticals-qms`) uses this API as its only data source when `VITE_API_URL` is set.

| Area | Endpoints |
|---|---|
| Accounts | `POST /auth/register` (Sales or Support), `POST /auth/login` |
| Contacts | `GET/POST /api/contacts`, `PUT/DELETE /api/contacts/{id}` (Sales, own records) |
| Quotations | `GET/POST /api/quotes`, `PUT/DELETE /api/quotes/{id}`, `POST /api/quotes/{id}/duplicate`, `PUT /api/quotes/{id}/decision` (Management approves or rejects) |
| Reference data | `GET /api/tests` (laboratory test catalogue), `GET /api/departments` |
| Sales statistics | `GET /api/sales/metrics?period=` |
| Support | `/api/samples`, `/api/complaints` (tickets with status history), `GET /api/support/stats` |
| Management | `GET /api/management/overview` (departments, employees, workload, forecast), `/api/targets`, `GET /api/management/sales-staff` |
| Admin | `/api/admin/users`, `GET /api/admin/audit`, `GET /api/admin/overview` |

How it behaves like a real backend:
- The server creates ids (quote numbers `Q-2026-0001`, tickets `TKT-2026-0001`), timestamps and status history.
- Quotation totals, GST and amount in words are recalculated on the server; the client cannot set them.
- Every endpoint checks the JWT role: only Sales create quotes, only Management approves them, only Admin manages users.
- Sales see only their own contacts and quotes; Support, Management and Admin see all.
- Passwords are PBKDF2-hashed. Important actions are written to an audit log.
- Dashboard and analytics figures are calculated from saved data (nothing is hard-coded).

**Databases.** PostgreSQL is the production database and its schema is managed with EF Core migrations (`Data/Migrations`, applied automatically on start).
For quick local work the same code also runs on SQL Server Express (`./run-sqlserver.ps1`, database `ShivaPortal`) or SQLite; those create their tables
with `EnsureCreated`, so after a model change drop the local database and start again. Start the portal with `VITE_API_URL=http://localhost:5099`.

**Going live:** see `DEPLOY.md` (Render + PostgreSQL, with a Dockerfile and `render.yaml`). In production there are no demo accounts, no token shortcut,
no Swagger, CORS is limited to the sites you list, sign-in attempts are rate limited, disabled accounts stop working immediately, and the first administrator comes from configuration.

**Tests:** `dotnet test` runs 35 tests, including end-to-end HTTP tests of roles, ownership, server-side totals, approvals, settings, and production safety.

## Notes
- `/auth/token` is a demo shortcut; a real deployment would use an identity provider.
- Tax logic is isolated in `TaxCalculator` (injected via DI) and covered by xUnit tests.
