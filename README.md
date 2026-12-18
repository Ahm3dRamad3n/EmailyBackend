<div align="center">

# Emaily: Backend API

**The ASP.NET Core API behind Emaily**, a form-to-email routing service. A form posts to one public endpoint; Emaily renders your template and sends it through the email account you connected.

[**Live demo →**](https://emaily-plus.vercel.app/) · [**Frontend repository →**](https://github.com/Ahm3dRamad3n/Emaily)

</div>

---

## What it is

Emaily sits between a form and an inbox. You create a project, connect a sending account you already own, write an HTML template, and hand the project's public key to your form. Every submission is validated, stored, rendered and sent from a background job, then recorded in the project's history.

The API also covers accounts, plans and quotas, submission history and analytics, abuse controls, an admin panel, and three optional integrations (Google Sheets, a Telegram bot, AI summaries).

The client for this API lives in the [frontend repository](https://github.com/Ahm3dRamad3n/Emaily).

## Project status

Emaily is an educational project, built end to end: database, API, background jobs, security, the frontend, and a live deployment you can sign up for and use.

Its scope limits are deliberate:

- **No payment provider is integrated.** The subscribe endpoint accepts the Free plan only; a paid plan is activated by an admin through `POST /api/admin/subscribe`.
- Everything else described below is implemented and running in the deployed instance.

## Features

- **Public submission API:** one endpoint per project, keyed by a public API key, with three access modes (frontend, backend, hybrid) and an optional domain allow-list.
- **Five ways to send:** Gmail OAuth, Microsoft OAuth, Resend, SendGrid, or any SMTP server with an app password.
- **HTML templates:** subject, body, recipients, reply-to, CC/BCC, `{{placeholders}}`, save-to-history, auto-reply chains, reCAPTCHA v2 and App Check protection.
- **Attachments:** up to 5 MB per file, limited by plan, type-checked and stored privately.
- **Delivery history:** every submission with its status, stored payload and rendered HTML, error message, AI summary, and a manual retry.
- **Analytics:** volume and success rate per account and per project, over the last 14 days.
- **Plans and quotas:** monthly email quota, per-plan limits on projects, services, templates and attachments, and automatic locking of resources above the plan's limits.
- **Integrations:** Google Sheets row logging, Telegram bot notifications through a companion bot service, AI summaries of submissions.
- **Admin panel API:** users, projects, templates, services, bans, plans and system logs.
- **Abuse controls:** per-policy rate limits, ownership checks, escalating bans, HTML sanitization, SSRF guards.

## How sending works

1. **Submit.** The form posts JSON to `POST /api/submit/{publicApiKey}`. The API resolves the project by its public key (active, not deleted, not locked) and the owning user (active).
2. **Authorize the request.** Depending on the project's access mode, the request must either carry the project's private key (`sec_…`) or come from an allowed origin; a private key on a frontend request is rejected. reCAPTCHA v2 and App Check are verified only for frontend requests. The template must belong to the project, be active, and not be locked.
3. **Persist.** The submission is written with status `Pending`. If the template has save-to-history off, the payload and rendered HTML are stored as empty strings and the submission is flagged as private data.
4. **Queue.** A Hangfire job is enqueued for that submission. The HTTP response does not wait for the send.
5. **Atomic claim.** The job first performs a conditional update, `UPDATE … SET Status='Processing' WHERE Id=@id AND Status='Pending'`, and only the caller that flips exactly one row continues. A second delivery of the same job finds nothing to claim, logs it, and exits. This is what makes a duplicate job harmless.
6. **Quota.** The remaining quota is decremented with a conditional update (`WHERE RemainingQuota > 0`). If no row was updated, the submission is routed to the quota path: on a paid plan it is marked `QuotaExceeded`; on the Free plan the row is deleted so no submission data is kept, and the user's overage counter is incremented.
7. **Render.** Placeholders are replaced, the recipient and reply-to addresses are validated after substitution, and the final HTML is checked with HtmlSanitizer.
8. **Send.** The email goes out through the template's service, or through the first service linked to the project when the template has none. Quota is refunded if rendering or sending fails.
9. **Record.** Success sets `Sent` (or `Resent` on a retry) and `SentAt`; failure sets `Failed` with the provider's error message. Integrations run after a successful send and never change the send result.

**Retries are manual only.** Automatic retries are switched off globally (`AutomaticRetryAttribute { Attempts = 0 }`), so Hangfire never re-runs a failed send. `POST /api/submissions/{id}/retry` requeues a submission that is `Failed` or `QuotaExceeded`; it refuses anything already sent, still pending, currently processing, private (not saved to history), or whose template or project is deleted or locked. The retried submission is claimed through the same atomic transition.

## Sending providers

| Provider type | What the user supplies | How the mail is sent | Stored as |
|---|---|---|---|
| `OAuth` (Gmail) | Google account consent | Gmail API `users/me/messages/send` (scope `gmail.send`, offline access) | Access and refresh tokens, AES-GCM encrypted |
| `OAuth` (Microsoft) | Microsoft account consent | Microsoft Graph `me/sendMail` (scopes `Mail.Send`, `User.Read`, `offline_access`) | Access and refresh tokens, AES-GCM encrypted |
| `ApiKey` (Resend) | API key | `POST https://api.resend.com/emails` | API key, AES-GCM encrypted |
| `ApiKey` (SendGrid) | API key | `POST https://api.sendgrid.com/v3/mail/send` | API key, AES-GCM encrypted |
| `AppPassword` (SMTP) | Host, port, username, app password | MailKit over TLS | App password, AES-GCM encrypted |

Notes that come from the code:

- OAuth tokens are refreshed when they are within one minute of expiry, and the refreshed tokens are written back encrypted.
- SMTP app-password services accept ports 25, 465, 587 and 2525 only; port 465 uses implicit TLS, the others use STARTTLS. The host must resolve to public addresses (a guard against pointing the server at internal hosts).
- There is no failover between providers. If a send fails, the submission fails with the provider's message and waits for a manual retry.
- The platform's own mail (verification, password reset, subscription notices, support notifications, ban alerts) goes through a separate system SMTP account configured in `SystemEmail:*`, `SYSTEM_SMTP_USERNAME` and `SYSTEM_SMTP_ENCRYPTED_PASSWORD`.

## Templates and placeholders

A template holds the subject, the HTML body, the recipient (`ToEmail`, optional name), optional reply-to, CC and BCC, the sending service, the history flag, the bot-protection settings, and the auto-reply settings.

Placeholders use double braces and are replaced literally:

```
Hello {{FullName}},

We received your message about {{Topic}}.
```

- The name may contain letters, digits, underscore, hyphen and dot, with optional spaces inside the braces (`{{ FullName }}`).
- Values substituted into the **HTML body** are HTML-encoded; values substituted into the subject, recipient name, recipient address and reply-to have line breaks removed.
- An unknown placeholder is left in the text as written.
- The rendered recipient address and reply-to must be valid email addresses, or the send fails.
- The rendered HTML is validated again with HtmlSanitizer; if the sanitizer would have to remove a tag, attribute or style, the request is rejected instead of silently shipping a cleaned body.
- On create and update, template HTML is validated with expressions allowed, so `{{…}}` inside attributes does not trip the check.

**Auto-reply.** With auto-reply enabled, a successful send creates a new submission from the linked auto-reply template (same project, not locked) and sends it, consuming quota again. The chain tracks visited template ids and stops with a `Failed` submission if a template repeats, so a loop cannot run forever.

## Attachments

- **5 MB per file.** Larger files are rejected.
- **Accepted types**, checked by file signature, not by the extension or the client's content type: `.png`, `.jpg`, `.jpeg`, `.pdf`, `.docx`, `.xlsx`, `.zip`, `.txt`. `.txt` has no magic bytes, so its content is checked for plain text instead.
- Files are uploaded to a **private** Azure Blob container (`templates`); the invoice container is `invoices`.
- The stored content type is chosen by the server from the extension, and the stored file name is the base name only.
- The database keeps the blob URL; every response that returns a file (template attachments, invoice PDFs) returns a **short-lived read SAS link valid for 10 minutes** instead.
- The number of attachments per template comes from the plan (`MaxAttachmentsPerTemplate`), checked before the upload and again inside the per-user lock before the row is written; an upload that loses the race is deleted from the container.

## Integrations

All three are per project, enabled per plan (`CanUseGoogleSheets`, `CanUseAi`, `CanUseTelegramBot`), and run after a successful send. A failing integration is logged and never changes the email result.

- **Google Sheets:** the project stores the spreadsheet URL. After each send the API appends a row to the first sheet of that spreadsheet: UTC timestamp, project id, recipient, subject, result, error. Authentication uses a service-account JSON key in `GOOGLE_SHEETS_CREDENTIALS`, so the sheet must be shared with that service account.
- **Telegram bot:** the API does not call Telegram. It posts the notification to a companion bot service at `BOT_WEBHOOK_URL`, authenticated with the `x-internal-key` header carrying `INTERNALM2M_MASTER_KEY`. The bot then reads back through `GET /api/webhooks/bot/*` (quota, projects, submissions) and can trigger a retry through `POST /api/webhooks/bot/submission/{id}/retry`. The integration's config value is the Telegram chat id, and adding it sends a verification message through the bot.
- **AI summary:** after a successful send, the API asks an OpenAI-compatible endpoint for a short bullet summary of the email and stores it on the submission (`AiSummary`). Providers are tried in order: Groq (`qwen/qwen3.8-27b`), Gemini (`gemini-flash-latest`), GitHub Models (`gpt-4o-mini`). Keys that are not configured are skipped, the client timeout is 30 seconds, and the first non-empty answer wins.

## Security

**Credentials at rest.** Every stored sending credential is encrypted with **AES-256-GCM**: API keys, SMTP app passwords, and OAuth access and refresh tokens (on first save and again on relink and refresh). The key is the SHA-256 of `ENCRYPTION_MASTER_KEY`; each value is stored as Base64 of `nonce (12 bytes) | tag (16 bytes) | ciphertext`, and decryption fails loudly if a byte was changed. The system SMTP password (`SYSTEM_SMTP_ENCRYPTED_PASSWORD`) is stored in the same format and decrypted at startup.

The API never returns a stored credential. `GET /api/services` returns `secretApiKey: null` with `hasKey`, and `password: null` with `hasPassword`; OAuth services report only the provider, the token expiry and whether the account is connected.

Not covered by the encryption helper, because they are not sending credentials: the per-template reCAPTCHA and App Check secrets, and integration configuration values (Telegram chat id, spreadsheet URL). They are stored as entered.

**Tokens.**

| Token | Lifetime | Notes |
|---|---|---|
| Access (JWT, HS256) | 10 minutes | Issuer, audience, signature and lifetime validated with zero clock skew; a `purpose=login` claim is required, so verification and reset tokens cannot be used as sessions |
| Refresh | 7 days | 32 random bytes, Base64; rotated on every use; reusing a used token revokes every refresh token for that user |
| Email verification | 5 minutes | Single use, revoked in memory after registration |
| Password reset | 5 minutes | Single use, revoked after the reset |

Logout revokes the supplied refresh token in SQL and blacklists the current access token in process memory until it expires. The blacklist is per instance.

**Login protection.** Five failed attempts for one email address lock that address out for 10 minutes. BCrypt runs even for unknown addresses (against a dummy hash) so response timing does not reveal whether an account exists.

**Rate limits** (fixed or sliding windows, `429` with `Retry-After` when available):

| Policy | Limit | Partition | Applied to |
|---|---|---|---|
| `forOAuth` | 15 requests / minute (sliding) | client IP | auth and OAuth controllers |
| `forSubmit` | 20 requests / minute (sliding) | public API key + client IP | `POST /api/submit/{publicApiKey}` |
| `forSupport` | 5 requests / 10 minutes (fixed) | client IP | `POST /api/support` |
| `perUser` | 60 requests / minute (fixed, queue of 2) | user id, or client IP when anonymous | all authenticated resource controllers |
| `perUserWrite` | 20 requests / minute (sliding) | user id | create/update actions and unlock endpoints |
| (none) | disabled | (none) | admin controller and the internal bot webhook controller |

**Per-user locking.** Anything that counts before it inserts (creating a project, service, template, integration, attachment, or relinking an OAuth account) runs inside a SQL Server transaction that takes `UPDLOCK, ROWLOCK` on the user's row, so two concurrent requests for the same user cannot both pass the plan limit.

**Blob storage.** Both containers are created with no anonymous access. Files are only ever read through a read-only SAS link generated on the server with a 10-minute lifetime.

**Ban escalation.** A `403` from an ownership check is recorded as a violation for the authenticated email, or the client IP when anonymous. Each violation adds `weight / 5` points (the unauthorized-access weight is 5, so one point) in a two-hour window; five points trigger an automatic ban. Levels 1 to 8 last 1 minute, 5 minutes, 15 minutes, 1 hour, 6 hours, 24 hours, 7 days and 30 days. Admins can ban, pardon or reduce a level.

**Bot protection.** reCAPTCHA v2 is verified against Google's siteverify endpoint; when the response includes a hostname it must match the project's allow-list, and when it includes a score it must be at least 0.5. App Check tokens are validated as JWTs: HS256 with the template's secret, or RS256 with the issuer the owner configured (Firebase App Check JWKS for `firebaseappcheck.googleapis.com`, or the issuer's OIDC discovery document), with a public-HTTPS check before any discovery fetch. Backend-mode submissions bypass both.

**Input and transport.** DTOs use model validation and custom attributes. Kestrel caps request bodies at 2 MB globally, with 3 MB on submit and 5 MB on support. HTTPS redirection and HSTS (outside Development), `X-Content-Type-Options: nosniff`, `Referrer-Policy: no-referrer`, and removal of `X-Powered-By`. Forwarded headers are honoured from the platform's proxy. CORS allows the configured `ClientUrl` with credentials for the app, and any origin for the submit and support endpoints (CORS is not used as authentication anywhere).

**OAuth connection flow.** `POST /api/oauth/start` (authenticated) returns a data-protected, single-use state valid for 90 seconds, bound to the user, the provider, the frontend origin and a per-flow browser cookie valid for 5 minutes. The frontend posts that state to `POST /api/oauth/launch`, which checks the origin and the cookie, then challenges the provider. The callback resolves the mailbox (Google email claim, or Microsoft Graph `/me?$select=mail`), stores the tokens server-side, and returns a small HTML page that posts `oauth_done` or `oauth_error` to the opener window, restricted to the configured frontend origin. **The tokens never reach the browser.**

## Tech stack

| Area | What is used |
|---|---|
| Runtime | .NET 8 (`net8.0`), ASP.NET Core Web SDK |
| Data | EF Core 8.0.8, SQL Server, generic repository + unit of work |
| Background jobs | Hangfire 1.8.25 (SQL Server storage), plus two hosted services |
| Auth | JWT bearer (HS256), BCrypt.Net-Next 4.2.0, Google and Microsoft OAuth handlers |
| Email | MailKit 4.17.0 (SMTP), plus direct HTTP calls to Resend, SendGrid, Gmail API and Microsoft Graph |
| Storage | Azure.Storage.Blobs 12.30.0 (attachments and invoice PDFs), QuestPDF 2026.8.0 (invoice PDFs) |
| Safety | HtmlSanitizer 9.2.1039, FileSignatures 7.3.0 |
| Integrations | Google.Apis.Sheets.v4 1.75.0.4178, OpenAI-compatible HTTP endpoints |
| Docs | Swashbuckle 6.6.2, Swagger UI in Development only |
| Config | DotNetEnv 3.2.0 loads a local `.env` when present |

## Project structure

```
Emaily.API/                  ASP.NET Core host
├── Controllers/             one controller per resource area
├── Authorization/           ownership requirement and handler per resource
├── Filters/                 ownership filters, internal API key filter
├── Extensions/              claims and request helpers
├── Middlewares/             ban check, forbidden-request recording
├── Properties/              launch profiles
├── appsettings.json         non-secret defaults
└── Program.cs               startup: auth, CORS, rate limits, Hangfire, pipeline

Emaily.BLL/                  business logic
├── Attributes/              validation attributes (prefixes, emails, access modes, …)
├── DTOs/                    request and response objects, grouped by area
├── Helpers/
│   ├── EmailTemplateBuilder.cs     HTML for the platform's own emails
│   ├── HtmlSecurityValidator.cs    sanitizer wrapper
│   ├── UrlSafety.cs                public-host checks
│   ├── BanCacheWarmupHelper.cs     loads active bans at startup
│   ├── SubscriptionMonitorHelper.cs daily subscription job
│   ├── Services/            encryption, tokens, sending, attachments, logs, plans,
│   │                        bans, webhooks, OAuth state, user lock
│   └── Interfaces/          interfaces for the above
├── Interfaces/              service interfaces
├── Services/                auth, projects, services, templates, submissions,
│                            integrations, billing, analytics, admin, users
└── DependencyInjection.cs   service registration, Hangfire, retry policy

Emaily.DAL/                  data layer
├── Entities/                entity classes and EmailyDbContext
├── Entities Constants/      status, provider and access-mode constants
├── Interfaces/              repository and unit-of-work contracts
└── Repositories/            implementations, including the atomic transitions
```

There is no `Jobs` or `Workers` folder; the background work lives in `Emaily.BLL/Helpers` and is enqueued through `IBackgroundJobClient`.

## Configuration

Every value below is read from environment variables or a `.env` file (loaded by DotNetEnv when present) or from `appsettings.json`. Missing required values throw at startup or when the owning service is constructed, so a partial configuration fails immediately rather than at send time.

| Variable | Required | Used for |
|---|---|---|
| `DB_CONNECTION_STRING` | yes | EF Core and Hangfire SQL Server storage |
| `JWT_SECRET_KEY` | yes | signing and validating tokens |
| `JWT_ISSUER`, `JWT_AUDIENCE` | yes | token issuer and audience |
| `GOOGLE_CLIENT_ID`, `GOOGLE_CLIENT_SECRET` | yes | Google OAuth handler and token refresh |
| `MICROSOFT_CLIENT_ID`, `MICROSOFT_CLIENT_SECRET` | yes | Microsoft OAuth handler and token refresh |
| `HANGFIRE_LOGIN`, `HANGFIRE_PASSWORD` | yes | Basic Auth on the Hangfire dashboard |
| `ENCRYPTION_MASTER_KEY` | yes | AES-GCM key material for stored credentials |
| `BS_CONNECTION_STRING` | yes | Azure Blob connection string (see the note below) |
| `SYSTEM_SMTP_USERNAME` | yes | system SMTP account |
| `SYSTEM_SMTP_ENCRYPTED_PASSWORD` | yes | system SMTP password, encrypted with `ENCRYPTION_MASTER_KEY` |
| `ADMIN_EMAIL` | yes | destination for support, complaint and ban notifications |
| `BOT_WEBHOOK_URL` | yes | base URL of the companion Telegram bot service |
| `INTERNALM2M_MASTER_KEY` | yes | shared secret for the bot bridge (outgoing `x-internal-key` header, incoming `/api/webhooks/bot/*`) |
| `GOOGLE_SHEETS_CREDENTIALS` | yes | service-account JSON for the Sheets integration |
| `ClientUrl` | yes | frontend origin: CORS, email links, OAuth origin checks (set in `appsettings.json`) |
| `SystemEmail:SmtpHost`, `SystemEmail:SmtpPort`, `SystemEmail:FromEmail` | yes | system SMTP endpoint and sender |
| `SystemEmail:FromName` | no | defaults to `Emaily System` |
| `PageSize` | yes | page size for list endpoints (`20` in `appsettings.json`) |
| `AiSettings:GroqKey`, `AiSettings:GeminiKey`, `AiSettings:GithubKey` | no | AI summary providers; a missing key skips that provider |
| `ASPNETCORE_ENVIRONMENT` | no | selects Development (Swagger, relaxed dashboard SSL) or production behaviour |

Two requirements that are easy to miss:

- **`BS_CONNECTION_STRING` must include the storage account key.** The API signs 10-minute read SAS links for every file it returns; a SAS-only or managed-identity-only connection string cannot sign, and the API returns an empty URL and logs the failure.
- **`BOT_WEBHOOK_URL` and `INTERNALM2M_MASTER_KEY` are required for startup**, because the Telegram integration and the bot bridge are wired unconditionally. There is no `TELEGRAM_BOT_TOKEN` in this codebase: the bot token belongs to the companion bot service.

The repository's `.gitignore` excludes `.env`, `appsettings.Development.json`, publish profiles and `*.sln`, so no secrets and no solution file are committed.

## Local setup

Prerequisites: the .NET 8 SDK, a SQL Server instance with a schema that matches `EmailyDbContext`, and an Azure Storage account (for attachments) or the attachment features will fail at upload time.

```bash
git clone https://github.com/Ahm3dRamad3n/EmailyBackend
cd EmailyBackend

# 1. Provide configuration: create a .env next to the API project
#    (or set the same names as environment variables). Never commit it.

# 2. Run the API
dotnet run --project Emaily.API
```

- The `https` launch profile listens on `https://localhost:7104` and `http://localhost:5123`; the `http` profile on `http://localhost:5123`.
- Swagger UI is served at `/swagger` in Development.
- The Hangfire dashboard is at `/hangfire`, behind the configured Basic Auth credentials.
- To connect the frontend, set its `BASE_URL` to `https://localhost:7104/api`.

Because `ClientUrl` is also used for OAuth origin checks and CORS, a local run needs it to match the origin you actually browse from (for example `http://localhost:3000` if you serve the frontend there).

## Database setup

- The schema is not created by the application, and **the repository contains no EF migrations, SQL scripts or seed data.** Provision a SQL Server database that matches the EF model before the first run.
- A **Free plan must exist**: the code looks it up by `MonthlyPrice == 0 && IsActive` at registration, at subscription expiry, and when a paid subscription is downgraded. Without it, new accounts get no subscription and the monitor logs a critical error.
- Plans, and every other row the app needs, are otherwise managed through the admin endpoints.
- The submission status column is a plain string of up to 20 characters; the values the code writes are listed below.

**Submission statuses:** `Pending` (written on submit and on requeue), `Processing` (claimed by the job), `Sent`, `Resent` (successful retry), `Failed`, `QuotaExceeded`. `Discarded` is declared as a constant but nothing assigns it.

## API overview

All routes are under `/api`. `User` means a bearer token; `Admin` means the `Admin` role. Full request and response schemas are in Swagger in Development.

| Area | Endpoints |
|---|---|
| Auth | `POST /auth/send-verification-email`, `/auth/register`, `/auth/login`, `/auth/refresh-token`, `/auth/forgot-password`, `/auth/reset-password`; `POST /auth/logout` and `DELETE /auth/delete-account` (User) |
| OAuth | `POST /oauth/start` (User), `POST /oauth/launch`, `GET /oauth/callback` |
| User | `GET/PUT/DELETE /user/me`, `PUT /user/password`, `GET /user/quota` |
| Projects | `GET/POST /projects`, `GET/PUT/DELETE /projects/{id}`, `POST /projects/{id}/keys`, `PUT /projects/{id}/status`, `PUT /projects/{id}/access-mode`, `PUT /projects/{id}/unlock` |
| Services | `GET/POST /services`, `PUT/DELETE /services/{id}`, `PUT /services/{id}/status`, `PUT /services/{id}/unlock` |
| Project ↔ service | `GET /projects/{id}/services`, `POST /projects/{id}/services/{serviceId}`, `DELETE /projects/{id}/services/{serviceId}` |
| Templates | `GET/POST /projects/{id}/templates`, `GET/PUT/DELETE /templates/{id}`, `PUT /templates/{id}/status`, `PUT /templates/{id}/unlock` |
| Attachments | `POST /attachments/upload/{templateId}` (multipart `file`), `DELETE /attachments/{attachmentId}` |
| Integrations | `GET/POST /projects/{id}/integrations`, `PUT /integrations/{integrationId}`, `PUT /integrations/{integrationId}/status`, `DELETE /integrations/{integrationId}` |
| Submissions | `GET /projects/{id}/submissions?page=1`, `GET /submissions/{id}`, `GET /submissions/{id}/status`, `POST /submissions/{id}/retry` |
| Public | `POST /submit/{publicApiKey}`, `POST /support` |
| Billing | `GET /billing/plans`, `GET /billing/subscription`, `POST /billing/subscribe` (Free plan only), `GET /billing/invoices` |
| Analytics | `GET /analytics/overview`, `GET /analytics/projects/{id}` |
| Admin | `/admin/dashboard`, `/admin/analytics`, `/admin/users` (+ `/search`, `/{id}/details`, `/{id}/status`, `/{id}/projects`), `/admin/banned` (GET/POST/PUT/DELETE, `/search`, `/{ip}`), `/admin/plans`, `/admin/projects`, `/admin/templates`, `/admin/services`, `/admin/logs` (each with paging and search), `POST /admin/subscribe` |
| Internal bot bridge | `GET /webhooks/bot/quota`, `/webhooks/bot/projects`, `/webhooks/bot/submissions/{projectId}`, `/webhooks/bot/submission/{id}`, `POST /webhooks/bot/submission/{id}/retry`, requires the `x-internal-key` header |

**Submitting a form** (frontend mode, the shape most forms use):

```bash
curl -X POST https://your-api/api/submit/pub_xxxxxxxx \
  -H "Content-Type: application/json" \
  -H "Origin: https://your-site.example" \
  -d '{
        "templateId": "t_xxxxxxxx",
        "recaptchaToken": "…",
        "fields": { "FullName": "Sara", "Topic": "Pricing" }
      }'
```

The response is `{ "message": "The email has been successfully queued.", "status": "Success" }`; the actual delivery result appears in the project's submission history. In backend mode, add `privateKey` and, if you want to override the template's recipient, `recipientEmail` and `recipientName`.

## Background processing

- **Hangfire** uses the same SQL Server database as the app, with a server registered in `AddBusinessLogicLayer`. Jobs are enqueued for public submissions, retries, support notifications and admin ban alerts. Job filters keep completed jobs for one day and set automatic retries to zero.
- **`subscription-monitor`** is a recurring job at `0 6 * * *` (06:00 UTC daily). It emails a reminder three days before a paid plan expires, expires paid subscriptions and moves the account to the Free plan with its limits, and renews Free subscriptions monthly while resetting the quota and overage counter.
- **`LogDatabaseProcessor`** drains an in-memory channel of up to 10,000 log entries (dropping the oldest when full) and writes them to the `SystemLogs` table in batches of up to 100.
- **`BanCacheWarmupHelper`** loads active bans into memory at startup so a restart does not lift a ban.
- The Hangfire dashboard is at `/hangfire` with Basic Auth. `RequireSsl` and `SslRedirect` are enabled outside Development.

## Deployment

- The current deployment is an Azure App Service (Windows) instance; the app is configured for that platform's forwarded headers, and `AllowedHosts` names the site.
- Everything the app needs comes from application settings (environment variables). There is no `Dockerfile`, no compose file and no CI workflow in the repository.
- The frontend's `vercel.json` allows the deployed API origin in `connect-src` and `form-action`; a different API host means editing that file too.
- Swagger is off outside Development; HSTS is on.

## Known limitations

- No payment provider. `POST /api/billing/subscribe` accepts the Free plan only, and the invoice PDF it generates is recorded as `Paid`; paid plans are activated by an admin.
- No automatic retries for failed sends; recovery is the manual retry endpoint.
- No provider failover between sending services.
- The access-token blacklist and the ban/point counters live in process memory, so they are not shared between instances.
- Template reCAPTCHA/App Check secrets and integration config are stored unencrypted.
- The Google handler's default scopes are not cleared before `gmail.send` is added, so the consent screen asks for the handler's defaults as well.
- `Discarded` is an unused submission status.
- No automated tests and no migrations in the repository.

## Screenshots

<!-- Add images to docs/screenshots/ and replace this comment with a table, for example:

| Dashboard | Template editor | Submission history |
|---|---|---|
| ![](docs/screenshots/dashboard.png) | ![](docs/screenshots/template-editor.png) | ![](docs/screenshots/history.png) |
-->

The live demo at [emaily-plus.vercel.app](https://emaily-plus.vercel.app/) shows the same screens.

## Author

**Ahmed Ramadan**, [portfolio and contact](https://ahm3dramad3n.github.io/portfolio/en/contact.html)

## License

Released under the **Emaily Personal & Educational License**, see [`LICENSE`](./LICENSE) for the authoritative text. In short: you may read, study and learn from the code and reuse snippets for personal or educational purposes; you may not use the Emaily name, logo or design system, host a clone as your own product, or use it commercially. The software is provided "as is", without warranty of any kind.
