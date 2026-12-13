# MVP Production Deployment

Use this runbook to deploy the TOEICMaster backend on Render and the frontend on Vercel with Neon PostgreSQL, Upstash Redis, and Cloudflare R2.
Run migrations and seeds manually from a trusted workstation against the intended Neon database before routing learner traffic to the deployment.
Keep production secrets in the hosting dashboards or a local secret store, not in the repository, shell history, screenshots, or shared logs.

## 1. Provision Neon and apply migrations

Create a dedicated Neon project and database for production.
Use a least-privilege application role for the Render service and a migration role with schema permissions for the manual migration.
Use Neon's direct, non-pooler endpoint for migrations; the hostname must not contain `-pooler`.
Convert the Neon URL to an Npgsql connection string, for example `Host=<direct-host>;Database=<database>;Username=<migration-role>;Password=<secret>;SSL Mode=VerifyFull;Channel Binding=Require`.
Load the direct connection string into `ConnectionStrings__Postgres` from your local secret store and verify the host and database name before applying migrations.
Run from the backend repository root:

```sh
dotnet tool restore
dotnet restore TOEICMaster.slnx --locked-mode
dotnet build TOEICMaster.slnx -c Release --no-restore
dotnet ef database update --project src/TOEICMaster.Infrastructure --startup-project src/TOEICMaster.Api --configuration Release --no-build
```

The deployed service does not apply migrations on startup.
Set its `ConnectionStrings__Postgres` to the separate application connection string, using a pooled endpoint if appropriate and keeping TLS verification enabled.

## 2. Provision Upstash Redis

Create an Upstash Redis database and use its Redis TLS endpoint, not its HTTPS REST endpoint.
Set `ConnectionStrings__Redis=rediss://default:<password>@<host>.upstash.io:6379` in Render.
If the password contains URI-reserved characters, percent-encode the password before inserting it into the URI.
Omitting the setting uses an in-memory distributed cache on that process only; values are not shared across instances and are lost on restart.
A configured Redis service that is unreachable still fails readiness rather than switching caches silently.
Keep `REDIS_PASSWORD` for local Compose only.

## 3. Provision Cloudflare R2

Create these six private R2 buckets:

- `exam-media`
- `profile-avatars`
- `speaking-media`
- `speaking-recordings`
- `writing-images`
- `knowledge-images`

Use the R2 S3 API endpoint for both backend storage calls and presigned URLs.
Configure the backend with the following settings and use API credentials scoped to its storage operations.

| Variable | Value |
| --- | --- |
| `Minio__Endpoint` | `<account-id>.r2.cloudflarestorage.com` |
| `Minio__PublicEndpoint` | `<account-id>.r2.cloudflarestorage.com` |
| `Minio__UseSsl` | `true` |
| `Minio__AccessKey` | R2 S3 access key ID |
| `Minio__SecretKey` | R2 S3 secret access key |

The endpoint settings take a hostname, not an `https://` URL.
Keep the buckets private and let the API issue presigned URLs.
For each bucket that browsers access directly, configure CORS for the exact Vercel production origin; do not use a wildcard.
From the backend root, use an operator credential with permission to manage bucket CORS and an environment file outside the checkout containing the endpoint and credentials.
Preview, then apply with a fresh backup path per bucket:

```sh
python3 -m pip install boto3 python-dotenv
python3 scripts/configure-storage-cors.py --env-file "$R2_ENV_FILE" --bucket exam-media --origin "$FRONTEND_ORIGIN"
python3 scripts/configure-storage-cors.py --env-file "$R2_ENV_FILE" --bucket exam-media --origin "$FRONTEND_ORIGIN" --apply --backup-file "$HOME/exam-media-cors-before.json"
```

Repeat for the other buckets used by direct browser requests, replacing the bucket and backup filename.
The readiness check lists buckets, so confirm the runtime credential can make that request as well as access the required objects.

## 4. Configure SMTP and Render

For Gmail SMTP, enable 2-Step Verification on an account allowed to create App Passwords and generate a dedicated App Password.
Set `Smtp__Host=smtp.gmail.com`, `Smtp__Port=587`, `Smtp__Security=StartTls`, `Smtp__Username` to the Gmail address, `Smtp__Password` to the App Password, and `Smtp__FromAddress` to that address or an authorized sender.
Set `Smtp__EnableHealthCheck=false` so readiness does not connect or authenticate on each probe.
**Render Free blocks outbound SMTP on ports 25, 465, and 587, including direct delivery through Gmail.**
If verification and password-reset email must work, use a Render instance that allows Gmail SMTP on port 587 or configure a compatible SMTP relay on an allowed port before launch.
Disabling the probe does not disable sending or make blocked SMTP traffic work; confirm actual delivery with a smoke test.

Create a Render Docker Web Service from the backend repository and select the Free instance type for an MVP that does not depend on blocked SMTP egress.
Use the repository `Dockerfile` and do not override its entrypoint.
Set `PORT=8080` or keep Render's assigned `PORT`; the image uses that variable as the listener port.
Set Render's health check path to `/health/live` and use `/health/ready` only for manual dependency checks.

| Variable | Value |
| --- | --- |
| `ASPNETCORE_ENVIRONMENT` | `Production` |
| `AllowedHosts` | Render service hostname and any API custom hostname, separated by semicolons without schemes or paths |
| `Cors__AllowedOrigins__0` | Exact frontend origin, such as `https://app.example.com`, without a trailing slash |
| `ForwardedHeaders__TrustAllProxies` | `true` only when Render controls the forwarded headers and direct access is blocked |
| `ForwardedHeaders__ForwardLimit` | `2` for the expected trusted ingress chain |
| `Google__ClientId` | The same Google OAuth web client ID as the frontend |
| `Jwt__SigningKey` | An independently generated secret of at least 32 characters |
| `EmailVerification__HashKey` | A different independently generated secret of at least 32 characters |

Add the Neon, Redis, R2, and SMTP settings from the preceding sections.
Do not enable trust-all forwarding on a directly reachable API or use wildcard host and origin settings.

## 5. Configure Vercel

Import the frontend repository into Vercel and configure the Production environment separately from Preview.
Authorize the exact production frontend origin in the Google OAuth web client.

| Variable | Value |
| --- | --- |
| `API_BASE_URL` | Render API HTTPS origin, without `/api/v1` |
| `AUTH_SESSION_SECRET` | A unique high-entropy secret for this Vercel environment |
| `GOOGLE_CLIENT_ID` | The Google OAuth web client ID |
| `TRUST_PROXY_HEADERS` | `true` behind trusted Vercel ingress |
| `API_UPSTREAM_TIMEOUT_MS` | `45000` |
| `API_UPLOAD_TIMEOUT_MS` | `60000` |
| `ADMIN_PREVIEW` | `false` |

Vercel Functions have a default 4.5 MB request body limit, so keep uploads through the Next.js backend-for-frontend below that limit including multipart overhead.
Raising the upstream timeout does not raise the request size limit.
For larger objects, use the app's direct-to-R2 presigned upload flow where supported.

## 6. Seed the production dataset

Run the backend seed commands from the workstation, not on Render startup.
Load the intended Neon and R2 settings into the workstation process; in particular, set `ConnectionStrings__Postgres` explicitly so an existing local `.env` cannot select another database.
Set `AdminBootstrap__Email` and `AdminBootstrap__Password` from a secure store and optionally set `AdminBootstrap__DisplayName`.
`--seed-admin` requires `Development` locally; this does not change the deployed service's environment.
Use `--no-launch-profile` to avoid implicit environment overrides and remove the bootstrap credentials from the workstation environment afterward.

```sh
ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/TOEICMaster.Api -c Release --no-build --no-launch-profile -- --seed-admin
ASPNETCORE_ENVIRONMENT=Production dotnet run --project src/TOEICMaster.Api -c Release --no-build --no-launch-profile -- --seed-flashcards
```

Follow the dataset runbooks for media and actor prerequisites before executing these commands.

- **Listening and Reading:** Upload the Listening assets with `python3 scripts/upload-lr-listening-media.py --bundle-dir "$LR_LISTENING_BUNDLE" --env-file "$R2_ENV_FILE"` and follow the [Listening seed runbook](lr-listening-seed.md).
- **Additional Reading:** Follow the [Reading seed runbook](lr-reading-seed.md) to select the dataset and actor or to import separate Reading Practice items.
- **Writing:** Validate and upload the bundle with `python3 scripts/seed-writing-data.py --bundle-dir "$WRITING_BUNDLE" --env-file "$R2_ENV_FILE" --upload` after following the [Writing seed runbook](writing-seed-data.md).
- **Speaking:** Follow the [Speaking seed runbook](speaking-seed-data.md) and review the draft tests before publishing.

```sh
ASPNETCORE_ENVIRONMENT=Production TOEICMASTER_LR_LISTENING_BUNDLE_DIR="$LR_LISTENING_BUNDLE" dotnet run --project src/TOEICMaster.Api -c Release --no-build --no-launch-profile -- --seed-lr-listening
ASPNETCORE_ENVIRONMENT=Production LrSeed__ReadingDatasetPath="$LR_READING_DATASET" LrSeed__ActorUserId="$ADMIN_USER_ID" dotnet run --project src/TOEICMaster.Api -c Release --no-build --no-launch-profile -- --seed-lr-reading
ASPNETCORE_ENVIRONMENT=Production WritingSeed__BundleDirectory="$WRITING_BUNDLE" dotnet run --project src/TOEICMaster.Api -c Release --no-build --no-launch-profile -- --seed-writing
python3 scripts/seed-speaking-data.py --check
python3 scripts/seed-speaking-data.py --base-url "$API_ORIGIN" --image-asset-map "$HOME/speaking-seed-assets.json"
```

Skip the additional Reading command if the intended Reading content already comes from the Listening bundle.
Set `SPEAKING_ADMIN_EMAIL` to the new administrator before running the Speaking import; the script prompts for the password.

## 7. Verify and troubleshoot

- Check `curl --fail "$API_ORIGIN/health/live"` for HTTP 200 and `Healthy`.
- Check `curl --fail "$API_ORIGIN/health/ready"` manually for PostgreSQL, configured Redis, and R2 connectivity; a passing response does not verify SMTP when its probe is disabled.
- Exercise Vercel sign-in, open seeded L&R, Speaking, and Writing content, and confirm a learner can load the built-in flashcards.
- Verify that a browser can load a presigned media URL and perform a supported direct upload from the production origin.
- Test account verification or password reset with a controlled mailbox and confirm receipt before enabling those flows for users.
- If readiness fails, check Render logs for the failing dependency and verify the target and permissions without printing credentials or signed URLs.

Provider references: [Render port binding](https://render.com/docs/web-services#port-binding), [Render Free restrictions](https://render.com/docs/free), [R2 presigned URLs](https://developers.cloudflare.com/r2/api/s3/presigned-urls/), and [Vercel Function limits](https://vercel.com/docs/functions/limitations).
