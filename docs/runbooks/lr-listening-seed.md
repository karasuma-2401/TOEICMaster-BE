# TOEIC L&R Listening + 3 Full 200Q Exam Seed Runbook

This runbook uploads the 132 real Collins TOEIC Listening media files (112 MP3 audio clips + 20 Part 1 PNG photos) to Cloudflare R2 / MinIO object storage and idempotently seeds:

1. **Collins ETS Score Profile** (complete 0–100 raw-to-scaled conversion table for Listening & Reading).
2. **3 Published 200-question Full L&R Exams** (`TOEIC-LR-PRACTICE-01`, `TOEIC-LR-PRACTICE-02`, `TOEIC-LR-PRACTICE-03`) combining Collins Listening blocks with the Reading datasets (`toeic-reading-v2` and `collins-reading-practice`).
3. **112 Published Listening Practice Bank items** (`196` unique questions across Parts 1–4) into `lr_exercise_bank_items` & `lr_exercise_bank_questions`.

> **Repository rule:** Never commit `.mp3`, `.wav`, `.png`, `.jpg`, `.xlsx`, `.zip`, raw dataset JSONs, or `.env` files containing credentials into the git repository. Only object keys (`exam-media/seed/toeic-lr/listening/collins-01/...`) are stored in the database.

---

## Prerequisites

- Download or unzip `Collins-Listening-Seed-Bundle.zip` into a local folder `<BUNDLE_DIR>` containing:
  - `collins-listening-dataset.json`
  - `media-manifest.json`
  - `reading-inputs/toeic-reading-v2.json`
  - `reading-inputs/collins-zip/collins-reading-practice.json`
  - `audio/part1..part4/*.mp3` (112 files)
  - `images/*.png` (20 files)
- Ensure your `.env` (or target env file) configures `DATABASE_CONNECTION_STRING` and R2/MinIO credentials (supports both `Minio__Endpoint` / `MINIO_ROOT_USER` / `MINIO_ROOT_PASSWORD` / `Minio__UseSsl` and `MINIO_ENDPOINT` / `MINIO_ACCESS_KEY` / `MINIO_SECRET_KEY` / `MINIO_BUCKET` / `MINIO_USE_SSL`).
- Note: `.venv` (or Python 3 with `boto3` and `python-dotenv`) is used by `scripts/upload-lr-listening-media.py`.

---

## Step 1: Upload Listening Media Assets to R2 / MinIO

```powershell
python scripts/upload-lr-listening-media.py `
  --bundle-dir "<BUNDLE_DIR>" `
  --env-file ".env"
```

The script verifies every file byte size against `media-manifest.json`, skips objects already present with matching size (pass `--force` to overwrite), uploads all 132 objects under `exam-media/seed/toeic-lr/listening/collins-01/{audio,images}/...`, and confirms `HEAD` + presigned `GET` HTTP `200` on sample MP3 & PNG assets.

---

## Step 2: Seed Local PostgreSQL Database

```powershell
# 1. Apply EF Core migrations
dotnet ef database update --project src/TOEICMaster.Infrastructure --startup-project src/TOEICMaster.Api

# 2. Ensure an Admin actor account exists (required as CreatedBy/UpdatedBy on bank items)
dotnet run --project src/TOEICMaster.Api -- --seed-admin

# 3. Seed Listening Practice Bank + 3 Full 200Q L&R Exams + Complete Score Profile
$env:TOEICMASTER_LR_LISTENING_BUNDLE_DIR = "<BUNDLE_DIR>"
dotnet run --project src/TOEICMaster.Api -- --seed-lr-listening
```

Re-running `--seed-lr-listening` is 100% idempotent (guarded by `pg_advisory_xact_lock`, existing `ExamMediaAsset`, `ScoreProfile`, `Exam`, and `LrExerciseBankItem` checks).

---

## Step 3: Deploy / Seed to Neon DB (Testing / Staging)

1. Copy `.env` to a temporary file **outside git** (e.g. `D:\temp\.env.neon`) and replace only `DATABASE_CONNECTION_STRING` with your Neon connection string (`Host=<neon-host>;Database=<db>;Username=<user>;Password=<pass>;SSL Mode=Require;Trust Server Certificate=true`), keeping the same Cloudflare R2 `Minio__Endpoint` / `MINIO_ROOT_USER` / `MINIO_ROOT_PASSWORD` keys (media is already uploaded on R2 `exam-media`).
2. Temporarily point `DATABASE_CONNECTION_STRING` for `dotnet ef database update` (since `Program.cs` reads `.env` at design time unless `TOEICMASTER_SEED_ENV_FILE` is set or `DATABASE_CONNECTION_STRING` is switched), OR run EF migrations + `--seed-admin` + `--seed-lr-listening` like this:

```powershell
$env:TOEICMASTER_SEED_ENV_FILE = "D:\temp\.env.neon"
$env:TOEICMASTER_LR_LISTENING_BUNDLE_DIR = "<BUNDLE_DIR>"

# Note: `dotnet ef` runs App startup configuration; if you keep local .env in place,
# pass `--connection "<YOUR_NEON_CONN_STRING>"` explicitly to `dotnet ef database update`:
dotnet ef database update --project src/TOEICMaster.Infrastructure --startup-project src/TOEICMaster.Api --connection "<YOUR_NEON_NPGSQL_CONNECTION_STRING>"

# Seed Admin + Listening Practice Bank + 3 Full L&R Exams into Neon DB
dotnet run --project src/TOEICMaster.Api -- --seed-admin
dotnet run --project src/TOEICMaster.Api -- --seed-lr-listening
```

---

## Step 4: Verify Seed Counts in PostgreSQL

```sql
SELECT "Code", "Title", "Status" FROM exams WHERE "Code" LIKE 'TOEIC-LR-PRACTICE-%' ORDER BY "Code";
SELECT er."ExamId", COUNT(*) AS question_count
FROM exam_questions eq
JOIN exam_revisions er ON er."Id" = eq."ExamRevisionId"
GROUP BY er."ExamId";
SELECT "Part", COUNT(*) AS bank_items
FROM lr_exercise_bank_items
WHERE "Status" = 'Published'
GROUP BY "Part"
ORDER BY "Part";
```

Expected Listening bank counts (`lr_exercise_bank_items` where `Status = 'Published'`):
- `Part1`: `20` items (`20` Qs)
- `Part2`: `50` items (`50` Qs)
- `Part3`: `21` items (`63` Qs)
- `Part4`: `21` items (`63` Qs)
- `Total Listening`: `112` items (`196` Qs) + `3` Published `200`-question Full L&R exams (`600` exam questions) + complete `202`-entry `Collins ETS Score Profile`.
