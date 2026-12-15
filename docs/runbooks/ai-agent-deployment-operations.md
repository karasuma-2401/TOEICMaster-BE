# AI Agent Deployment Operations Playbook

Use this playbook when an AI coding agent inspects, verifies, updates, or troubleshoots the deployed TOEICMaster stack.
Read [MVP Production Deployment](mvp-production-deployment.md) for initial provisioning, database role SQL, R2 CORS configuration, and dataset seeding commands.

---

## 1. AI Agent Autonomy and Security Boundaries

Follow these operational boundaries unless the user explicitly overrides them for a specific action:

1. **Autonomous read-only actions:**
   - Check `/health/live`, `/health/ready`, `/api/system/ping`, and public frontend routes with `curl`.
   - Inspect Render service metadata, deploys, and logs (`render:get_service`, `render:list_deploys`, `render:get_deploy`, `render:list_logs`).
   - Inspect Vercel project metadata, deployments, and env metadata (`vercel:get_project`, `vercel:list_deployments`, `vercel:get_deployment`, `vercel:filter_project_envs` with `decrypt: "false"`).
   - Run read-only `SELECT` diagnostics in NeonDB (`neon:run_sql`).
2. **Require explicit user confirmation before:**
   - Running EF Core migrations (`dotnet ef database update`) or production seed commands.
   - Executing any DDL, `INSERT`, `UPDATE`, or `DELETE` SQL against NeonDB.
   - Adding, editing, or deleting environment variables on Render or Vercel.
   - Pushing Git commits to remote branches or triggering production deployments.
3. **Zero-secret rule:**
   - Never commit `.env`, `.env.local`, API keys, app passwords, signing keys, or database connection strings to Git.
   - Never echo secrets, verification codes, reset tokens, password hashes, `SecurityStamp`, or `email_outbox_messages."TextBody"` in tool output, logs, or replies.
   - Avoid calling `render:list_environment_variables` or `vercel:filter_project_envs` with `decrypt: "true"` unless troubleshooting specifically requires inspecting a non-secret configuration key.

---

## 2. Live Infrastructure Inventory (Non-Secret)

| Component | Provider | Identifier / Name | Region / Tier | Public URL or Endpoint |
| --- | --- | --- | --- | --- |
| **Frontend (`TOEICMaster-FE`)** | Vercel | Project `toeicmaster-fe` (`prj_x9DhVtV3PHUkqG0nNhV5oOBoS6qh`), team `team_mnqaYQy4oOL0ABmei1maz7Ri` | `iad1`, Node `24.x`, Next.js | `https://toeicmaster-fe.vercel.app` |
| **Backend (`TOEICMaster-BE`)** | Render | Web service `toeicmaster-be` (`srv-dcfn32om7kps73ev97e0`), workspace `tea-dcbqiu7lk1mc73fcs4ig` | `singapore`, Docker (`./Dockerfile`), `free` | `https://toeicmaster-be.onrender.com` |
| **PostgreSQL** | Neon | Project `toeicmaster-mvp` (`dark-breeze-33602837`), branch `br-tiny-frog-bifw6x43` | `aws-ap-southeast-1`, Postgres 16 | Managed Neon host (`ConnectionStrings__Postgres` in Render) |
| **Redis** | Upstash | Database `toeicmastermvp` (`9e11e608-5091-4ae2-a9e8-e6043720c9db`) | `ap-southeast-1` | `rediss://` TLS endpoint (`ConnectionStrings__Redis` in Render) |
| **Email Transport** | Resend | Verified domain `phamhoangthai.site` (`ap-northeast-1`) | HTTPS (`443`) | Sender `TOEICMaster <noreply@phamhoangthai.site>` |
| **Google OAuth 2.0** | Google Auth Platform | Public Web Client ID `1028501821398-b3fpiigadsk7sfkciivc71tul65mpk61.apps.googleusercontent.com` | Global | Authorized JS origin `https://toeicmaster-fe.vercel.app` |

Notes on current git tracking:
- Render service `srv-dcfn32om7kps73ev97e0` was initially configured on branch `feat/mvp-deployment-readiness` from `https://github.com/karasuma-2401/TOEICMaster-BE`.
- Always verify the active branch with `render:get_service` before triggering a deploy, and update the Render and Vercel production branch settings after merging into `dev` or `main`.

---

## 3. Environment Variable Inventory (Keys Only)

### Render (`srv-dcfn32om7kps73ev97e0`)

- **Runtime & HTTP:** `ASPNETCORE_ENVIRONMENT=Production`, `PORT=8080`, `AllowedHosts`, `Cors__AllowedOrigins__0=https://toeicmaster-fe.vercel.app`, `ForwardedHeaders__TrustAllProxies`, `ForwardedHeaders__ForwardLimit`.
- **Database & Cache:** `ConnectionStrings__Postgres`, `ConnectionStrings__Redis` (`rediss://...`).
- **Auth & Security:** `Jwt__SigningKey`, `EmailVerification__HashKey`, `Google__ClientId`.
- **Storage (Cloudflare R2):** `Minio__Endpoint`, `Minio__PublicEndpoint`, `Minio__UseSsl=true`, `Minio__AccessKey`, `Minio__SecretKey`.
- **Email (Resend active on Render Free):** `Resend__Enabled=true`, `Resend__ApiKey`, `Resend__FromAddress=noreply@phamhoangthai.site`, `Resend__FromName=TOEICMaster`, `Smtp__EnableHealthCheck=false`.
- **Optional AI / Speech:** `Gemini__*`, `AzureSpeech__*` when enabled.

### Vercel (`prj_x9DhVtV3PHUkqG0nNhV5oOBoS6qh`, `production` target)

- `API_BASE_URL=https://toeicmaster-be.onrender.com` (origin only, without `/api/v1`)
- `AUTH_SESSION_SECRET`
- `GOOGLE_CLIENT_ID` (must exactly match Render `Google__ClientId`)
- `TRUST_PROXY_HEADERS=true`
- `API_UPSTREAM_TIMEOUT_MS`
- `API_UPLOAD_TIMEOUT_MS`
- `API_HEALTH_TIMEOUT_MS`
- `ADMIN_PREVIEW=false`

---

## 4. Platform-Specific MCP Procedures and Gotchas

### Render (`TOEICMaster-BE`)

1. **Coordinating env var changes with code pushes:**
   - Call `render:update_environment_variables` with `deploy: false` and `replace: false` before pushing code.
   - Never pass `replace: true` unless intentionally replacing every environment variable on the service.
2. **Deploying code changes:**
   - Push to the branch reported by `render:get_service`.
   - Wait ~15 seconds and check `render:list_deploys`; if GitHub auto-deploy did not queue a deploy for the new commit, call `render:trigger_deploy` with `clearCache: false`.
   - Use `schedule` (60-90 seconds) between `render:get_deploy` checks until `status` becomes `live`.
3. **Free tier behavior:**
   - Idle Render Free services spin down and cold-start on the next request.
   - Render Free blocks outbound SMTP ports `25`, `465`, and `587`, which caused Gmail SMTP outbox retries to time out; keep Resend (`Resend__Enabled=true`) enabled on Free instances.
4. **Log filtering quirk:**
   - If `render:list_logs` filtered by `level: ["error"]` fails or omits .NET console output, query `type: ["app"]` with explicit `startTime` / `endTime` and `text` substrings instead.

### Vercel (`TOEICMaster-FE`)

1. **Inspecting env vars safely:**
   - Call `vercel:filter_project_envs` with `decrypt: "false"` to retrieve env variable `id` values and `target` scopes without pulling secrets into context.
2. **Updating `sensitive` env vars:**
   - When calling `vercel:edit_project_env` on a `sensitive` variable such as `GOOGLE_CLIENT_ID`, send only `requestBody: { value: "..." }`.
   - Sending `key` or `type` in `requestBody` triggers `400 BAD_REQUEST: You cannot change the key of a Sensitive Environment Variable`.
3. **Applying env var changes:**
   - Vercel env edits do not take effect on existing deployments.
   - Trigger a production redeploy via `vercel:create_deployment` (`deploymentId` from `vercel:list_deployments`, `name: "toeicmaster-fe"`, `project: "prj_x9DhVtV3PHUkqG0nNhV5oOBoS6qh"`, `target: "production"`).
   - Confirm `readyState == "READY"` and `alias` includes `toeicmaster-fe.vercel.app` via `vercel:get_deployment`.
4. **Deployment protection on preview URLs:**
   - `ssoProtection.enabled` protects preview hostnames (`*-tylerpalms-projects.vercel.app`), so run public smoke tests against `https://toeicmaster-fe.vercel.app`.

---

## 5. Safe Diagnostics and Verification Checklist

### Core health checks

```sh
curl --fail -i https://toeicmaster-be.onrender.com/health/live
curl --fail -i https://toeicmaster-be.onrender.com/health/ready
curl --fail -i https://toeicmaster-fe.vercel.app/api/system/ping
```

Expected results:
- Backend `/health/live` and `/health/ready` return `200 Healthy` (note that a passing `/health/ready` skips SMTP when Resend is active or `Smtp__EnableHealthCheck=false`).
- Frontend `/api/system/ping` returns `200` with `{"service":"TOEICMaster","status":"ok"}`.

### BFF CSRF origin rule

State-changing requests to `https://toeicmaster-fe.vercel.app/api/...` enforce `sameOrigin(request)` and return `403 {"title":"Invalid request.","status":403}` if `Origin` is omitted.
When running `curl` smoke tests against a state-changing BFF route, include `-H "Origin: https://toeicmaster-fe.vercel.app"`.

### Email outbox diagnostics (NeonDB read-only)

`EmailOutboxStatus` values: `0 = Pending`, `1 = Sent`, `2 = Failed` (`EmailOutboxProcessor.MaxAttempts = 5`).
Never select `"TextBody"`, `CodeHash`, `PasswordHash`, or `SecurityStamp`.

```sql
SELECT "Id", "To", "Subject", "Status", "AttemptCount", "NextAttemptAtUtc", "CreatedAtUtc", "SentAtUtc", "LastError"
FROM email_outbox_messages
ORDER BY "CreatedAtUtc" DESC
LIMIT 20;
```

```sql
SELECT u."Id", u."Email", u."IsActive", u."CreatedAtUtc", u."EmailVerifiedAtUtc",
       c."SentAtUtc" AS challenge_sent, c."ExpiresAtUtc" AS challenge_expires, c."FailedAttempts"
FROM users u
LEFT JOIN email_verification_challenges c ON c."UserId" = u."Id"
WHERE lower(u."Email") = lower('<user-email>');
```

### Google OAuth verification

```sh
curl -sS https://toeicmaster-fe.vercel.app/login | grep -oE "[0-9]+-[a-zA-Z0-9]+\.apps\.googleusercontent\.com"
curl -sS https://toeicmaster-fe.vercel.app/register | grep -oE "[0-9]+-[a-zA-Z0-9]+\.apps\.googleusercontent\.com"
curl -i -sS -X POST https://toeicmaster-fe.vercel.app/api/auth/google \
  -H "Origin: https://toeicmaster-fe.vercel.app" \
  -H "Content-Type: application/json" \
  -d '{"credential":"not-a-google-jwt","rememberMe":false}'
```

Expected results:
- Both `/login` and `/register` output the active Google Web Client ID matching Render `Google__ClientId`.
- The `/api/auth/google` probe returns `401 {"title":"Google credential is invalid or has expired.","status":401}`.
