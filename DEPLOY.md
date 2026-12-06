# Putting the portal online (Render + PostgreSQL + Vercel)

The API runs on **Render** with a free **PostgreSQL** database; the React site stays on **Vercel** and talks to it.

## 1. Push the API to GitHub
Create a repository for this folder (for example `quotation-api-dotnet`) and push the `portal-integration` branch (or merge it to `main`).

## 2. Create the API and database on Render
1. render.com -> **New -> Blueprint** -> choose the repository. It reads `render.yaml` and creates the database and the API.
2. When asked, fill in:
   - `Cors__Origins`: `https://shiva-analyticals-qms.vercel.app` (add other sites with commas; `*.vercel.app` allows preview links)
   - `Seed__AdminEmail` and `Seed__AdminPassword`: the first administrator (password 12+ characters)
3. Wait for the deploy, then open `https://<your-service>.onrender.com/healthz`. It should say `{"status":"ok"}`.
   The tables are created automatically by the migration on first start.

Notes: the free API sleeps after 15 minutes without use, so the first request can take up to a minute. The free Render database expires after 30 days (upgrade or export first).

## 3. Point the website at it
In Vercel -> the portal project -> Settings -> Environment Variables add
`VITE_API_URL = https://<your-service>.onrender.com` and redeploy. The public site now uses the real backend.

## 4. First sign-in
Sign in with the administrator you set. Create Management, Sales and Support accounts from **Admin -> User Management** (people can also sign up themselves as Sales or Support).

## Settings you can change without code
`Admin -> System Config` controls token lifetime, minimum password length, whether sign-up is open and the workload assumption.
Environment variables: `Jwt__Key` (required, 32+ characters), `Cors__Origins`, `Seed__DemoUsers` (true only for a throwaway demo),
`Swagger__Enabled` (true to expose Swagger), `RateLimit__AuthPerMinute` (default 10).

## Changing the database later
Add a migration, commit it, deploy; the app applies it on start:

    dotnet ef migrations add WhatChanged --project src/QuotationApi --output-dir Data/Migrations
